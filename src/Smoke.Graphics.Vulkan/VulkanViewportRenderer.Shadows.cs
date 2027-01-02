using Silk.NET.Vulkan;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.InteropServices;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>Shadow pass work for a successful present. Ticks are CPU stopwatch ticks for the fit and caster selection.</summary>
/// <remarks>
/// <see cref="Casters"/> counts poses drawn into the shadow map across all active cascades, including poses outside the
/// camera frustum whose bounds intersect the light volume. <see cref="InstanceBytes"/> are the caster instance bytes
/// packed after the color pass's instances; skinned casters are counted in <see cref="VulkanSkinningSubmission"/>.
/// </remarks>
public readonly record struct VulkanShadowSubmission(bool Enabled, int Casters, int DrawCalls, int InstanceBytes, long SelectionTicks)
{
    /// <summary>Number of shadow cascades rendered during this frame (0 when shadows were disabled).</summary>
    public int CascadeCount { get; init; }

    /// <summary>Bitmask of shadow cascade layers updated during this frame (0 bits denote cached layers).</summary>
    public uint RenderedCascadeMask { get; init; }

    /// <summary>Static opaque and masked triangles submitted across shadow cascades.</summary>
    public long SubmittedStaticTriangles { get; init; }
}

/// <summary>
/// Directional and cascaded shadow mapping: up to four depth-only passes from the scene light into a layered
/// 2D array shadow map, then a 3 × 3 percentage-closer lookup in the color pass selected per fragment by view depth.
/// </summary>
public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>Width and height of each shadow cascade layer in texels.</summary>
    public const int ShadowMapResolution = 2048;

    /// <summary>Maximum number of directional shadow cascades supported by the renderer and shaders.</summary>
    public const int MaxShadowCascades = 4;

    /// <summary>Maximum number of dynamic point or spot lights evaluated per frame.</summary>
    public const int MaxLocalLights = ClusteredLightGrid.MaxLights;

    /// <summary>Maximum number of shadow-casting local spot lights packed into the 2048×2048 atlas.</summary>
    public const int MaxLocalShadowLights = LocalShadowAtlasLayout.MaxShadowLights;

    private const float ShadowNormalOffsetTexels = 2.0f;
    private const float ShadowDepthBiasConstant = 1.25f;
    private const float ShadowDepthBiasSlope = 2.25f;
    private const float ShadowSplitLogWeight = 0.65f;

    // Matches SceneUniforms (std140) in viewport.frag. The shadow vertex shader reads SceneToShadow0..3.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SceneUniforms
    {
        public Matrix4x4 SceneToShadow0;
        public Matrix4x4 SceneToShadow1;
        public Matrix4x4 SceneToShadow2;
        public Matrix4x4 SceneToShadow3;
        // Wind: xy direction on the ground (unit), z seconds on a looping clock, w strength 0-1. Kept right after the matrices
        // so the vertex shaders can declare just this prefix.
        public Vector4 Wind;
        // xy: temporal anti-aliasing jitter in NDC, z: 1 when the diffuse ambient comes from the sky SH; right after Wind for
        // the same reason. w enables distant terrain material simplification.
        public Vector4 Jitter;
        public Vector4 PreviousWind;
        public Vector4 Wave0, Wave1, Wave2, Wave3;
        public Vector4 WaveTime;
        public Vector4 Ripple0, Ripple1, Ripple2, Ripple3;
        public Vector4 SplitDepths;
        public Vector4 TexelSizes;
        public Vector4 Parameters;
        public Vector4 FogColor;
        public Vector4 FogDistances;
        public Vector4 LightDirection;
        public Vector4 LightColor;
        public Vector4 SkyAmbient;
        public Vector4 GroundAmbient;
        public Vector4 AtmosphereParams;
        public Vector4 LocalLightCount;
        public Vector4 LocalLightPosRange0;
        public Vector4 LocalLightPosRange1;
        public Vector4 LocalLightPosRange2;
        public Vector4 LocalLightPosRange3;
        public Vector4 LocalLightColor0;
        public Vector4 LocalLightColor1;
        public Vector4 LocalLightColor2;
        public Vector4 LocalLightColor3;
        public Vector4 LocalLightDirOuter0;
        public Vector4 LocalLightDirOuter1;
        public Vector4 LocalLightDirOuter2;
        public Vector4 LocalLightDirOuter3;
        // Diffuse sky irradiance as nine SH coefficients (rgb, w unused), see SkyIrradiance. Appended last so the prefix the
        // shadow vertex shader reads is unchanged.
        public SkyShCoefficients SkySh;
        // Cloud shadows on the ground: x strength (0 off), yz drift of the cloud field in metres, w cloud coverage 0-1.
        public Vector4 CloudShadow;
        public Vector4 RainRegion;
        public Vector4 RainWeather;
        public Vector4 RainCellMeta;
        public RainCellShaderArray RainCells;
        // Volumetric cloud shadows: xy centre of the map in world XZ metres, z 1 / extent (0 when off), w floor of the layer.
        public Vector4 CloudShadowMap;
        // x wetness 0-1, y puddles 0-1, z rain occlusion cell size in metres (0 without a map), w sky light left under full cover.
        public Vector4 SurfaceWetness;
        // xy world XZ of the low corner of the rain occlusion window, z its width in metres, w rain intensity for puddle ripples.
        public Vector4 RainOcclusion;
        // Screen-space reflections against last frame: eye (xyz) and scale (w) of the history camera, its scene centre (xyz) and
        // history image (w, 0 or 1; -1 when off), its focal lengths (xy) and UV scale (zw).
        public Vector4 ReflectionEye;
        public Vector4 ReflectionCenter;
        public Vector4 ReflectionFocal;

        public void SetSceneToShadow(int cascade, in Matrix4x4 matrix)
        {
            switch (cascade)
            {
                case 0: SceneToShadow0 = matrix; break;
                case 1: SceneToShadow1 = matrix; break;
                case 2: SceneToShadow2 = matrix; break;
                default: SceneToShadow3 = matrix; break;
            }
        }

        public void SetLocalLight(int index, Vector4 posRange, Vector4 colorInner, Vector4 dirOuter)
        {
            switch (index)
            {
                case 0: LocalLightPosRange0 = posRange; LocalLightColor0 = colorInner; LocalLightDirOuter0 = dirOuter; break;
                case 1: LocalLightPosRange1 = posRange; LocalLightColor1 = colorInner; LocalLightDirOuter1 = dirOuter; break;
                case 2: LocalLightPosRange2 = posRange; LocalLightColor2 = colorInner; LocalLightDirOuter2 = dirOuter; break;
                default: LocalLightPosRange3 = posRange; LocalLightColor3 = colorInner; LocalLightDirOuter3 = dirOuter; break;
            }
        }
    }

    [System.Runtime.CompilerServices.InlineArray(SkyIrradiance.CoefficientCount)]
    private struct SkyShCoefficients
    {
        private Vector4 _first;
    }

    [System.Runtime.CompilerServices.InlineArray(ViewportRainCloud.MaxCells)]
    private struct RainCellShaderArray
    {
        private Vector4 _first;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct GpuPointLight
    {
        public Vector4 PosRangeSq;
        public Vector4 ColorInvRangeSq;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct GpuLocalLight
    {
        public Vector4 PosRange;
        public Vector4 ColorInner;
        public Vector4 DirOuter;
        public Vector4 ShadowMeta;
        public Vector4 SpotRight;
        public Vector4 SpotUp;
    }

    [System.Runtime.CompilerServices.InlineArray(LocalShadowAtlasLayout.MaxShadowLights)]
    internal struct SpotShadowMatrixArray { private Matrix4x4 _first; }

    [System.Runtime.CompilerServices.InlineArray(LocalShadowAtlasLayout.MaxShadowLights)]
    internal struct SpotShadowRectArray { private Vector4 _first; }

    [System.Runtime.CompilerServices.InlineArray(ClusteredLightGrid.MaxLights)]
    internal struct PointLightArray { private GpuPointLight _first; }

    [System.Runtime.CompilerServices.InlineArray(ClusteredLightGrid.MaxLights)]
    internal struct LocalLightArray { private GpuLocalLight _first; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct LocalLightSsbo
    {
        public SpotShadowMatrixArray SpotShadowMatrices;
        public SpotShadowRectArray SpotShadowAtlasRects;
        public PointLightArray PointLights;
        public LocalLightArray Lights;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ClusterGridInfo
    {
        public uint TilesX;
        public uint TilesY;
        public uint SlicesZ;
        public uint ActiveLights;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ClusterCell
    {
        public uint Offset;
        public uint Count;
    }

    [System.Runtime.CompilerServices.InlineArray(ClusteredLightGrid.ClusterCount)]
    internal struct ClusterCellArray { private ClusterCell _first; }

    [System.Runtime.CompilerServices.InlineArray(ClusteredLightGrid.MaxClusterLightIndices)]
    internal struct ClusterIndexArray { private uint _first; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ClusterGridSsbo
    {
        public Matrix4x4 ViewMatrix;
        public Vector4 DepthParams;
        public ClusterGridInfo GridInfo;
        public ClusterCellArray Cells;
        public ClusterIndexArray Indices;
    }

    /// <summary>
    /// Lights surfaces with diffuse sky irradiance from the atmosphere and sun (spherical harmonics, see
    /// <see cref="SkyIrradiance"/>). Off falls back to the two-colour hemisphere ambient, to compare the two.
    /// </summary>
    public bool SkyIrradianceEnabled { get; set; } = true;

    /// <summary>
    /// How much of the sun the shadow of a cloud removes, from 0 (no cloud shadows) to 1 (full dark). The pattern comes from a
    /// cloud layer projected along the sun direction onto the ground; its density follows the atmosphere's cloud coverage.
    /// </summary>
    public float CloudShadowStrength { get; set; } = 0.7f;

    /// <summary>Offset of the cloud field in metres. Advance it with the wind each frame to move the shadows over the ground.</summary>
    public Vector2 CloudShadowDrift { get; set; }

    /// <summary>Direction the wind blows over the ground (any length; normalised for the shader).</summary>
    public Vector2 WindDirection { get; set; } = new(0.8f, -0.6f);

    /// <summary>Wind strength from 0 (still) to 1 (strong gusts). Bends foliage cards that carry a wind weight and shimmers their colour.</summary>
    public float WindStrength { get; set; }

    public ViewportSwell Swell { get; set; }

    private DirectionalLight _light = DirectionalLight.Default;
    private readonly LocalLight[] _localLights = new LocalLight[MaxLocalLights];
    // Clustered lighting outperforms direct evaluation from 4 lights onward on AMD Radeon GPUs
    // (16L: 2.52 ms vs 2.98 ms; 256L: 8.15 ms vs 20.83 ms).
    // localLightCount.z bit 0 = clustered (1 or 3), bit 1 = all lights are unshadowed circular point lights (2 or 3).
    internal const int ClusteredLightThreshold = 4;

    internal static Vector4 LocalLightParameters(int count, float time, bool specular, bool allSimplePoints = false, bool? forceClustered = null)
    {
        var clustered = forceClustered ?? (count >= ClusteredLightThreshold);
        var mode = (clustered ? 1f : 0f) + (allSimplePoints ? 2f : 0f);
        return new(count, time, mode, specular ? 1f : 0f);
    }

    private int _localLightCount;
    private bool _localLightsAllSimplePoints = true;
    private readonly ReflectionProbe[] _reflectionProbes = new ReflectionProbe[ReflectionProbe.MaxProbes];
    private int _reflectionProbeCount;

    /// <summary>Primary directional light used for shading and directional shadow mapping.</summary>
    public DirectionalLight Light
    {
        get => _light;
        set => _light = value.DirectionToLight == Vector3.Zero ? DirectionalLight.Default : value;
    }

    /// <summary>Sets up to <see cref="MaxLocalLights"/> dynamic point or spot lights for subsequent frames.</summary>
    public void SetLocalLights(ReadOnlySpan<LocalLight> lights)
    {
        if (lights.Length > MaxLocalLights)
            throw new ArgumentOutOfRangeException(nameof(lights), $"At most {MaxLocalLights} local lights are supported.");
        lights.CopyTo(_localLights);
        _localLightCount = lights.Length;
    }

    /// <summary>Uploads a 24-node volumetric deformation lattice into a 1-based GPU slot (1..64).</summary>
    internal bool HasDeformationLatticeAllocation => _deformationLatticeBuffer.HasAllocation;

    public void SetDeformationLattice(int slot, in MeshDeformationLattice lattice)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _deformationLatticeBuffer.Set(slot, in lattice);
        if (ShadowsEnabled)
            _shadowCascadeCache.InvalidateAll();
    }

    /// <summary>Clears a 1-based GPU deformation lattice slot (1..64).</summary>
    public void ClearDeformationLattice(int slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _deformationLatticeBuffer.Clear(slot);
        if (ShadowsEnabled)
            _shadowCascadeCache.InvalidateAll();
    }

    /// <summary>Sets up to <see cref="ReflectionProbe.MaxProbes"/> box-projected reflection probes for IBL blending.</summary>
    public void SetReflectionProbes(ReadOnlySpan<ReflectionProbe> probes)
    {
        if (probes.Length > ReflectionProbe.MaxProbes)
            throw new ArgumentOutOfRangeException(nameof(probes), $"At most {ReflectionProbe.MaxProbes} reflection probes are supported.");
        for (var i = 0; i < probes.Length; i++)
        {
            ref readonly var p = ref probes[i];
            _reflectionProbes[i] = ReflectionProbe.CreateValidated(p.Position, p.BoxMin, p.BoxMax, p.Tint, p.Intensity, p.BlendDistance);
        }
        _reflectionProbeCount = probes.Length;
    }

    private DescriptorSetLayout _shadowSetLayout => _shadowDescriptors.Layout;
    private DescriptorSet _shadowSet => _shadowDescriptors.CurrentSet;
    private Pipeline _shadowPipeline;
    private Pipeline _instancedShadowPipeline;
    private Pipeline _maskedShadowPipeline;
    private Pipeline _instancedMaskedShadowPipeline;
    private int _primaryPoseCapacity = 1;
    private int[] _shadowCasters = new int[MaxShadowCascades];
    private readonly int[] _primaryCasterCounts = new int[MaxShadowCascades];
    private int[] _localShadowCasters = [];
    private readonly int[] _localShadowCasterCounts = new int[LocalShadowAtlasLayout.MaxShadowLights];
    private readonly ViewFrustum[] _lightVolumes = new ViewFrustum[MaxShadowCascades];
    private readonly ViewFrustum[] _localLightVolumes = new ViewFrustum[LocalShadowAtlasLayout.MaxShadowLights];
    private readonly ClusteredLightGrid _clusteredLightGrid = new();
    private readonly ClusterCell[] _clusterCellsScratch = new ClusterCell[ClusteredLightGrid.ClusterCount];
    private readonly GpuPointLight[] _pointLightsScratch = new GpuPointLight[ClusteredLightGrid.MaxLights];
    private readonly GpuLocalLight[] _localLightsScratch = new GpuLocalLight[ClusteredLightGrid.MaxLights];
    private int _activeLocalShadowCount;
    private readonly ShadowCascadeCacheTracker _shadowCascadeCache = new();
    private ShadowSceneBounds _shadowBounds = new(-Vector3.One, Vector3.One);
    private readonly Matrix4x4[] _cachedSceneToShadow = new Matrix4x4[MaxShadowCascades];
    private readonly ViewFrustum[] _cachedLightVolumes = new ViewFrustum[MaxShadowCascades];
    private readonly float[] _cachedTexelSizes = new float[MaxShadowCascades];
    private readonly float[] _cachedSplitDepths = new float[MaxShadowCascades];
    private uint _activeShadowDirtyMask;
    private SceneConstants _shadowSceneConstants;
    private float _shadowDistance = 60f;
    private float _shadowPenumbraDegrees = 2f;
    private int _shadowCascadeCount = 1;
    private int _shadowMapSize = ShadowMapResolution;
    private bool _useCoarseDistantTerrainShadows;
    private bool _shadowsEnabled = true;

    /// <summary>
    /// Renders the directional shadow pass and samples it in the color pass. Enabled by default; disable for A/B
    /// profiling. Changes apply to the next frame.
    /// </summary>
    public bool ShadowsEnabled
    {
        get => _shadowsEnabled;
        set
        {
            if (_shadowsEnabled == value)
                return;
            _shadowsEnabled = value;
            _shadowCascadeCache.InvalidateAll();
        }
    }

    // The loading screen draws no casters and runs before the game configures the renderer, so it must not size the shadow images.
    private bool DrawsShadows => _shadowsEnabled && !_loadingFrame;

    public ShadowCascadeUpdatePolicy ShadowCascadePolicy
    {
        get => _shadowCascadeCache.Policy;
        set => _shadowCascadeCache.Configure(value);
    }

    public (uint RenderedCascades, uint SkippedCascades) ShadowCascadeCacheStats =>
        (_shadowCascadeCache.RenderedCascadesTotal, _shadowCascadeCache.SkippedCascadesTotal);

    public void InvalidateShadowCache() => _shadowCascadeCache.InvalidateAll();

    /// <summary>
    /// Uses optional reduced-resolution geometry for resident streamed terrain in the outermost directional cascade.
    /// Disabled by default; color draws, physics, nearer cascades, and local-light shadows keep their existing geometry.
    /// </summary>
    public bool UseCoarseDistantTerrainShadows
    {
        get => _useCoarseDistantTerrainShadows;
        set
        {
            if (_useCoarseDistantTerrainShadows == value)
                return;
            _useCoarseDistantTerrainShadows = value;
            _shadowCascadeCache.InvalidateAll();
            UpdateDistantShadowMeshes(value);
        }
    }

    /// <summary>
    /// Shadow map width and height in texels (512, 1024, or 2048). Defaults to <see cref="ShadowMapResolution"/> (2048).
    /// </summary>
    public int ShadowMapSize
    {
        get => _shadowMapSize;
        set
        {
            if (value is not (512 or 1024 or 2048))
                throw new ArgumentOutOfRangeException(nameof(value), "ShadowMapSize must be 512, 1024, or 2048.");
            if (_shadowMapSize == value)
                return;
            _shadowMapSize = value;
            _shadowCascadeCache.InvalidateAll();
        }
    }

    /// <summary>
    /// Angular radius in degrees of the light that casts the directional shadows, 0 to 5. The sun is 0.27°; the default is wider,
    /// so the shadows of trees and roofs soften visibly while the contact shadow at the base of a caster stays sharp. 0 keeps the
    /// fixed filter of earlier versions.
    /// </summary>
    public float ShadowPenumbraDegrees
    {
        get => _shadowPenumbraDegrees;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotInRange(value, 0f, 5f);
            _shadowPenumbraDegrees = value;
        }
    }

    /// <summary>
    /// Number of directional shadow cascades (1 to <see cref="MaxShadowCascades"/>) split across the camera frustum up
    /// to <see cref="ShadowDistance"/>. Defaults to 1 so single-map scenes keep identical behavior unless cascades are
    /// requested.
    /// </summary>
    public int ShadowCascadeCount
    {
        get => _shadowCascadeCount;
        set
        {
            if (value is < 1 or > MaxShadowCascades)
                throw new ArgumentOutOfRangeException(nameof(value), $"Shadow cascade count must be between 1 and {MaxShadowCascades}.");
            if (_shadowCascadeCount == value)
                return;
            _shadowCascadeCount = value;
            _shadowCascadeCache.InvalidateAll();
        }
    }

    /// <summary>
    /// Farthest view depth, in scene units, that the shadow fit covers when the camera frustum is smaller than the scene
    /// bounds. Scene units are world units under a follow camera.
    /// </summary>
    public float ShadowDistance
    {
        get => _shadowDistance;
        set
        {
            if (!float.IsFinite(value) || value <= 1f)
                throw new ArgumentOutOfRangeException(nameof(value), "The shadow distance must be finite and above one scene unit.");
            if (_shadowDistance == value)
                return;
            _shadowDistance = value;
            _shadowCascadeCache.InvalidateAll();
        }
    }

    public VulkanShadowSubmission LastPresentedShadows { get; private set; }
    public long LastShadowSubmittedStaticTriangles { get; private set; }

    /// <summary>Depth format of the shadow map, chosen on the first frame; <see cref="Format.Undefined"/> before.</summary>
    public Format ShadowMapFormat => _shadowMap.Format;

    /// <summary>True when the format supports linear filtering, so each comparison fetch is a bilinear 2 × 2 test.</summary>
    public bool ShadowMapLinearFiltering => _shadowMap.LinearFiltering;

    /// <summary>Device-local bytes of the shadow map allocation.</summary>
    public ulong ShadowMapBytes => _shadowMap.MemoryBytes;

    private void EnsurePrimaryShadowCasterCapacity(int poseCount)
    {
        _primaryPoseCapacity = Math.Max(1, poseCount);
        var required = _primaryPoseCapacity * MaxShadowCascades;
        if (_shadowCasters.Length < required)
            _shadowCasters = new int[required];
    }

    private Span<int> GetPrimaryCascadeCasters(int cascade) =>
        _shadowCasters.AsSpan(cascade * _primaryPoseCapacity, _primaryPoseCapacity);

    private ReadOnlySpan<int> GetPrimarySelectedCasters(int cascade) =>
        _shadowCasters.AsSpan(cascade * _primaryPoseCapacity, _primaryCasterCounts[cascade]);

    private void EnsurePrimaryLocalShadowCasterCapacity(int poseCount)
    {
        var capacity = Math.Max(1, poseCount);
        var required = capacity * LocalShadowAtlasLayout.MaxShadowLights;
        if (_localShadowCasters.Length < required)
            _localShadowCasters = new int[required];
    }

    private Span<int> GetPrimaryLocalCascadeCasters(int localSlot) =>
        _localShadowCasters.AsSpan(localSlot * _primaryPoseCapacity, _primaryPoseCapacity);

    private ReadOnlySpan<int> GetPrimarySelectedLocalCasters(int localSlot) =>
        _localShadowCasters.Length == 0
            ? default
            : _localShadowCasters.AsSpan(localSlot * _primaryPoseCapacity, _localShadowCasterCounts[localSlot]);

    private void CreateShadowResources()
    {
        _shadowMap.SelectFormat();
        _shadowDescriptors.Create(_shadowMap.LinearFiltering);
        // EnsureShadowImages gives it the configured size on the first frame that draws cascades.
        _shadowMap.Create(1);
        _localShadowAtlas.Create(_shadowMap.Format, resolution: 1);
        _iblResources.Create();
        _deformationLatticeBuffer.Create();
        _sceneUniformRing.Create();
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            var localPtr = _localLightSsboRing.AcquireMappedPointer(slot, 1, out _);
            new Span<Matrix4x4>(&localPtr->SpotShadowMatrices, LocalShadowAtlasLayout.MaxShadowLights).Clear();
            new Span<Vector4>(&localPtr->SpotShadowAtlasRects, LocalShadowAtlasLayout.MaxShadowLights).Clear();
            new Span<GpuPointLight>(&localPtr->PointLights, ClusteredLightGrid.MaxLights).Clear();
            new Span<GpuLocalLight>(&localPtr->Lights, ClusteredLightGrid.MaxLights).Clear();

            var clusterPtr = _clusterGridSsboRing.AcquireMappedPointer(slot, 1, out _);
            clusterPtr->ViewMatrix = Matrix4x4.Identity;
            clusterPtr->DepthParams = new Vector4(0.1f, 1f, 1f, 1f);
            clusterPtr->GridInfo = new ClusterGridInfo
            {
                TilesX = ClusteredLightGrid.TilesX,
                TilesY = ClusteredLightGrid.TilesY,
                SlicesZ = ClusteredLightGrid.SlicesZ,
                ActiveLights = 0
            };
            new Span<ClusterCell>(&clusterPtr->Cells, ClusteredLightGrid.ClusterCount).Clear();
        }
        SetFogSceneBuffers();
        CreateRainOcclusionBuffers();
        CreateWaterRippleBuffers();
        _lightProbeSlotVersions?.AsSpan().Clear();
        var cloudShadowInfo = new DescriptorImageInfo(_iblResources.BrdfLutSampler, _defaultTextures.WhiteLinearView, ImageLayout.ShaderReadOnlyOptimal);
        GetCloudShadowDescriptor(ref cloudShadowInfo);
        _shadowDescriptors.WriteInitial(
            _shadowMap.ArrayView,
            _sceneUniformRing,
            _localLightSsboRing,
            _clusterGridSsboRing,
            _localShadowAtlas.View,
            _iblResources,
            _iblResources.ProbeRing,
            _deformationLatticeBuffer.Ring,
            cloudShadowInfo,
            _rainOcclusionRing,
            _waterRippleRing);
        // The post-processing targets replace these once they exist.
        _shadowDescriptors.UpdateReflectionHistory(_defaultTextures.BlackView, _defaultTextures.BlackView);
        _shadowMap.TransitionForSampling();
        _localShadowAtlas.TransitionForSampling();
    }

    private void WriteSceneUniforms(in SceneUniforms uniforms) =>
        _sceneUniformRing.Write(_frameIndex, in uniforms);

    /// <summary>
    /// Creates a depth-only pipeline for one caster path. It shares the color pipeline layout, so the same push
    /// constants, palette set and instance layouts place every caster.
    /// </summary>
    private Pipeline CreateShadowPipeline(string vertexShaderResource, PipelineVertexInputStateCreateInfo* vertexInput,
        PipelineLayout layout, string name, string? fragmentShaderResource = null) =>
        VulkanShadowPipelines.Create(
            _vk!, _device, _pipelineCache, _shadowMap.Format,
            vertexShaderResource, vertexInput, layout,
            ShadowDepthBiasConstant, ShadowDepthBiasSlope, name, fragmentShaderResource, _shaderOverrideDirectory);

    private void DestroyShadowPipelines()
    {
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _shadowPipeline);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _instancedShadowPipeline);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _maskedShadowPipeline);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _instancedMaskedShadowPipeline);
    }

    /// <summary>
    /// Gives the shadow images the size this frame needs. They start at one texel, so a game without shadows does not pay for them.
    /// </summary>
    private void EnsureShadowImages(bool cascades, bool localShadows)
    {
        // Another slot's set keeps the old view until its next frame, so the old image always waits in the queue.
        var size = _shadowMap.CurrentMapSize;
        if (size > _shadowMapSize || (cascades && size < _shadowMapSize))
            RetireAfterFramesInFlight(_shadowMap.Replace(_shadowMapSize));
        if (localShadows && _localShadowAtlas.CurrentResolution < LocalShadowAtlasLayout.AtlasResolution)
            RetireAfterFramesInFlight(_localShadowAtlas.Replace(LocalShadowAtlasLayout.AtlasResolution));
        _shadowDescriptors.BindShadowImages(_shadowMap.ArrayView, _localShadowAtlas.View);
    }

    private void DestroyShadowResources()
    {
        DestroyShadowPipelines();
        _sceneUniformRing.Destroy();
        _localLightSsboRing.DestroyAll();
        _clusterGridSsboRing.DestroyAll();
        _rainOcclusionRing.DestroyAll();
        _waterRippleRing.DestroyAll();
        _lightProbeVolumeRing?.DestroyAll();
        _localShadowAtlas.Destroy();
        _iblResources.Destroy();
        _deformationLatticeBuffer.Destroy();
        _shadowMap.Destroy();
        _shadowDescriptors.Destroy();
    }

    private readonly bool[] _probeSlotZeroed = new bool[MaxFramesInFlight];

    /// <summary>
    /// Fits the light's orthographic volume for each active cascade and writes the frame's shadow uniforms. Returns the
    /// number of active cascades written to <paramref name="lightVolumes"/>, or zero when this frame draws no shadows.
    /// </summary>
    /// <remarks>
    /// When <see cref="ShadowCascadeCount"/> is 1, the fit is the smaller of two spheres: the camera frustum slice from
    /// the near plane to <see cref="ShadowDistance"/> (clamped to the far side of the scene bounds), and the bounding
    /// sphere of the scene bounds given to <see cref="SetMeshInstances"/> or of the mesh. When multiple cascades are
    /// requested, the camera frustum slice <c>[near, far]</c> is split with a practical logarithmic-uniform distribution
    /// and each cascade is fitted to the smaller of its frustum-slice bounding sphere and the scene bounding sphere.
    /// A sphere keeps the texel size independent of the camera's rotation, and each sphere's center is snapped to whole
    /// shadow texels in world space, so a moving camera does not make shadow edges shimmer. Each cascade's depth range
    /// extends toward the light to the scene bounds so off-screen casters between the light and visible receivers still cast.
    /// </remarks>
    private int UpdateShadowFit(in SceneConstants scene, Vector3 eye, float aspect, float focalLength,
        float nearPlane, float farPlane, ref SceneUniforms uniforms, Span<ViewFrustum> lightVolumes)
    {
        var lightDirection = _light.DirectionToLight;
        uniforms.LightDirection = new Vector4(lightDirection, 0f);
        uniforms.LightColor = new Vector4(_light.Color * _light.Intensity, uniforms.LightColor.W);
        var scale = scene.ModelScale;
        var center = scene.ModelCenter;
        var localShadowCount = 0;
        var allSimplePoints = _localLightCount > 0;
        var localPtr = _localLightSsboRing.AcquireMappedPointer(_frameIndex, 1, out _);
        for (var i = 0; i < _localLightCount; i++)
        {
            ref readonly var light = ref _localLights[i];
            var spotSlot = -1;
            if (DrawsShadows && localShadowCount < LocalShadowAtlasLayout.MaxShadowLights &&
                ShadowCascadeFitter.FitSpotLight(in light, center, scale, out var spotMatrix, out var spotVolume))
            {
                spotSlot = localShadowCount++;
                localPtr->SpotShadowMatrices[spotSlot] = spotMatrix;
                localPtr->SpotShadowAtlasRects[spotSlot] = LocalShadowAtlasLayout.GetTileUvRect(spotSlot);
                _localLightVolumes[spotSlot] = spotVolume;
            }
            var isElliptical = light.BeamProfile != LocalLightBeamProfile.Circular &&
                light.OuterHorizontalTangent > 1e-4f && light.OuterVerticalTangent > 1e-4f;
            if (spotSlot >= 0 || isElliptical || light.OuterCosine > -0.99f)
                allSimplePoints = false;
            var colorInnerW = isElliptical ? light.InnerHorizontalTangent : light.InnerCosine;
            var dirOuterW = isElliptical ? light.OuterHorizontalTangent : light.OuterCosine;
            var shadowMeta = isElliptical
                ? new Vector4(spotSlot, (float)light.BeamProfile, light.InnerVerticalTangent, light.OuterVerticalTangent)
                : new Vector4(spotSlot, 0f, 0f, 0f);
            var spotRight = Vector4.Zero;
            var spotUp = Vector4.Zero;
            if (isElliptical)
            {
                var fwd = Vector3.Normalize(light.Direction);
                var upRef = light.UpAxis.LengthSquared() > 1e-6f ? Vector3.Normalize(light.UpAxis) : Vector3.UnitY;
                var rightRaw = Vector3.Cross(fwd, upRef);
                if (rightRaw.LengthSquared() < 1e-6f)
                {
                    upRef = MathF.Abs(Vector3.Dot(fwd, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
                    rightRaw = Vector3.Cross(fwd, upRef);
                }
                var r = Vector3.Normalize(rightRaw);
                var u = Vector3.Cross(r, fwd);
                spotRight = new Vector4(r, 0f);
                spotUp = new Vector4(u, 0f);
            }
            var posScene = (light.Position - center) * scale;
            var rangeScene = light.Range * scale;
            var rangeSq = rangeScene * rangeScene;
            var colorScaled = light.Color * light.Intensity;
            _pointLightsScratch[i] = new GpuPointLight
            {
                PosRangeSq = new Vector4(posScene, rangeSq),
                ColorInvRangeSq = new Vector4(colorScaled, rangeSq > 1e-12f ? 1f / rangeSq : 0f)
            };
            _localLightsScratch[i] = new GpuLocalLight
            {
                PosRange = new Vector4(posScene, rangeScene),
                ColorInner = new Vector4(colorScaled, colorInnerW),
                DirOuter = new Vector4(light.Direction, dirOuterW),
                ShadowMeta = shadowMeta,
                SpotRight = spotRight,
                SpotUp = spotUp
            };
        }
        if (_localLightCount > 0)
        {
            if (allSimplePoints)
                _pointLightsScratch.AsSpan(0, _localLightCount).CopyTo(new Span<GpuPointLight>(&localPtr->PointLights, _localLightCount));
            if (!allSimplePoints || IsGrassActive)
                _localLightsScratch.AsSpan(0, _localLightCount).CopyTo(new Span<GpuLocalLight>(&localPtr->Lights, _localLightCount));
        }
        _activeLocalShadowCount = localShadowCount;
        _localLightsAllSimplePoints = _localLightCount == 0 || allSimplePoints;

        uniforms.LocalLightCount = LocalLightParameters(_localLightCount, _atmosphereTime, SpecularLightingEnabled, allSimplePoints);

        if (Atmosphere is { } iblAtmo && iblAtmo.HasHemisphereAmbient)
        {
            _iblResources.PrepareSkyCubemap(
                _frameIndex,
                iblAtmo.HorizonColor,
                iblAtmo.ZenithColor,
                iblAtmo.SkyAmbientColor,
                iblAtmo.GroundAmbientColor,
                lightDirection,
                _light.Color * _light.Intensity);
        }

        if (_reflectionProbeCount > 0 || !_probeSlotZeroed[_frameIndex])
        {
            var probePtr = _iblResources.ProbeRing.AcquireMappedPointer(_frameIndex, 1, out _);
            probePtr->Count = (uint)_reflectionProbeCount;
            for (var i = 0; i < _reflectionProbeCount; i++)
            {
                ref readonly var p = ref _reflectionProbes[i];
                probePtr->Probes[i] = new GpuReflectionProbe
                {
                    PositionRadius = new Vector4((p.Position - center) * scale, 0f),
                    BoxMinBlend = new Vector4((p.BoxMin - center) * scale, p.BlendDistance * scale),
                    BoxMaxIntensity = new Vector4((p.BoxMax - center) * scale, p.Intensity),
                    TintUnused = new Vector4(p.Tint, 1f)
                };
            }
            _probeSlotZeroed[_frameIndex] = _reflectionProbeCount == 0;
        }
        if (_deformationLatticeBuffer.FlushFrame(_frameIndex, out var latticeBytes))
            _shadowDescriptors.UpdateStorageBuffer(_frameIndex, 8, _deformationLatticeBuffer.Ring.GetBuffer(_frameIndex).Handle, latticeBytes);

        if (((int)(uniforms.LocalLightCount.Z + 0.5f) & 1) != 0)
        {
            var view = Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitY);
            _clusteredLightGrid.Assign(
                _localLights.AsSpan(0, _localLightCount),
                center,
                scale,
                in view,
                nearPlane,
                farPlane,
                focalLength,
                aspect);

            var offsets = _clusteredLightGrid.CellOffsets;
            var counts = _clusteredLightGrid.CellCounts;
            for (var c = 0; c < ClusteredLightGrid.ClusterCount; c++)
                _clusterCellsScratch[c] = new ClusterCell { Offset = offsets[c], Count = counts[c] };

            var clusterPtr = _clusterGridSsboRing.AcquireMappedPointer(_frameIndex, 1, out _);
            clusterPtr->ViewMatrix = view;
            clusterPtr->DepthParams = new Vector4(
                nearPlane,
                _clusteredLightGrid.LogSliceFactor * MathF.Log(2f),
                ClusteredLightGrid.TilesX / MathF.Max(_renderExtent.Width, 1f),
                ClusteredLightGrid.TilesY / MathF.Max(_renderExtent.Height, 1f));
            clusterPtr->GridInfo = new ClusterGridInfo
            {
                TilesX = ClusteredLightGrid.TilesX,
                TilesY = ClusteredLightGrid.TilesY,
                SlicesZ = ClusteredLightGrid.SlicesZ,
                ActiveLights = (uint)_clusteredLightGrid.ActiveLightCount
            };
            _clusterCellsScratch.AsSpan().CopyTo(new Span<ClusterCell>(&clusterPtr->Cells, ClusteredLightGrid.ClusterCount));

            var indices = _clusteredLightGrid.LightIndices;
            if (!indices.IsEmpty)
                indices.CopyTo(new Span<uint>(&clusterPtr->Indices, indices.Length));
        }

        if (!DrawsShadows)
            return 0;

        var request = new ShadowCascadeFitRequest(
            lightDirection,
            center,
            scale,
            new BoundingBox3(_shadowBounds.Min, _shadowBounds.Max),
            eye,
            aspect,
            focalLength,
            nearPlane,
            farPlane,
            _shadowDistance,
            _shadowCascadeCount,
            _shadowMapSize,
            ShadowSplitLogWeight,
            ShadowNormalOffsetTexels);

        Span<Matrix4x4> sceneToShadow = stackalloc Matrix4x4[MaxShadowCascades];
        var cascadeCount = ShadowCascadeFitter.FitCascades(
            in request, sceneToShadow, lightVolumes,
            out uniforms.SplitDepths, out uniforms.TexelSizes, out uniforms.Parameters);
        if (cascadeCount == 0)
        {
            _activeShadowDirtyMask = 0u;
            return 0;
        }
        // y: tangent of the light's angular radius for the soft shadow penumbra (the fitter's copy of the first texel size is unread).
        uniforms.Parameters.Y = MathF.Tan(_shadowPenumbraDegrees * (MathF.PI / 180f));

        Span<float> worldRadii = stackalloc float[MaxShadowCascades];
        Span<float> texelArr = [uniforms.TexelSizes.X, uniforms.TexelSizes.Y, uniforms.TexelSizes.Z, uniforms.TexelSizes.W];
        Span<float> splitArr = [uniforms.SplitDepths.X, uniforms.SplitDepths.Y, uniforms.SplitDepths.Z, uniforms.SplitDepths.W];
        var invScale = 1f / MathF.Max(scale, 1e-6f);
        for (var c = 0; c < cascadeCount; c++)
            worldRadii[c] = texelArr[c] * invScale * (_shadowMapSize * 0.5f);

        var worldEye = center + eye * invScale;
        var dirtyMask = _shadowCascadeCache.BeginFrame(
            lightDirection, worldEye, worldRadii.Slice(0, cascadeCount),
            cascadeCount, _shadowDistance, _shadowMapSize, _useCoarseDistantTerrainShadows);

        for (var cascade = 0; cascade < cascadeCount; cascade++)
        {
            if ((dirtyMask & (1u << cascade)) != 0u)
            {
                _cachedSceneToShadow[cascade] = sceneToShadow[cascade];
                _cachedLightVolumes[cascade] = lightVolumes[cascade];
                _cachedTexelSizes[cascade] = texelArr[cascade];
                _cachedSplitDepths[cascade] = splitArr[cascade];
            }
            else
            {
                sceneToShadow[cascade] = _cachedSceneToShadow[cascade];
                lightVolumes[cascade] = _cachedLightVolumes[cascade];
                texelArr[cascade] = _cachedTexelSizes[cascade];
                splitArr[cascade] = _cachedSplitDepths[cascade];
            }
            uniforms.SetSceneToShadow(cascade, in sceneToShadow[cascade]);
        }

        uniforms.TexelSizes = new Vector4(texelArr[0], texelArr[1], texelArr[2], texelArr[3]);
        uniforms.SplitDepths = new Vector4(splitArr[0], splitArr[1], splitArr[2], splitArr[3]);

        _activeShadowDirtyMask = dirtyMask;
        return cascadeCount;
    }

    /// <summary>Records the depth-only shadow passes across active cascades. Instanced casters use the instance slots after the color pass's.</summary>
    private int RecordShadowPass(MeshResources? geometry, ReadOnlySpan<ViewportMeshInstance> instances, int cascadeCount,
        bool primaryInstanced, bool batchesInstanced, ref int firstInstance, ref int skinnedFirstInstance, bool skinnedCasters,
        int frameSlot, bool hasGrass)
    {
        var extent = new Extent2D((uint)_shadowMapSize, (uint)_shadowMapSize);
        var viewport = new Viewport(0, 0, _shadowMapSize, _shadowMapSize, 0, 1);
        var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = extent };
        var shadowSet = _shadowSet;
        var draws = 0;
        long submittedStaticTriangles = 0;

        for (var cascade = 0; cascade < cascadeCount; cascade++)
        {
            if ((_activeShadowDirtyMask & (1u << cascade)) == 0u)
                continue;
            VulkanDynamicRendering.TransitionImageLayout2(
                _vk!, _commandBuffer, _shadowMap.Image, ImageAspectFlags.DepthBit,
                ImageLayout.ShaderReadOnlyOptimal, ImageLayout.DepthStencilAttachmentOptimal,
                PipelineStageFlags2.FragmentShaderBit,
                PipelineStageFlags2.EarlyFragmentTestsBit | PipelineStageFlags2.LateFragmentTestsBit,
                AccessFlags2.ShaderReadBit,
                AccessFlags2.DepthStencilAttachmentReadBit | AccessFlags2.DepthStencilAttachmentWriteBit,
                baseArrayLayer: (uint)cascade, layerCount: 1);
            VulkanDynamicRendering.BeginDepthRendering(
                _vk!, _commandBuffer, _shadowMap.GetLayerView(cascade), extent,
                AttachmentLoadOp.Clear, clearDepth: 1f);
            _vk!.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
            _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &shadowSet, 0, null);

            var sceneConstants = _shadowSceneConstants;
            sceneConstants.ShadowCascade = cascade;

            var primaryCasters = GetPrimarySelectedCasters(cascade);
            if (!primaryCasters.IsEmpty)
            {
                draws += RecordShadowMeshCommands(geometry!, _meshPrimitives.Span, _meshMaterials.Span, instances,
                    primaryCasters, sceneConstants, primaryInstanced, firstInstance, ref submittedStaticTriangles);
                if (primaryInstanced)
                    firstInstance += primaryCasters.Length;
            }
            sceneConstants.InstanceEnabled = 1f;
            foreach (var batch in _meshBatches.Values)
            {
                var batchCasters = batch.GetSelectedCasters(cascade);
                if (batchCasters.IsEmpty)
                    continue;
                var useDistantShadowGeometry = UseCoarseDistantTerrainShadows && _shadowCascadeCount > 1 &&
                    cascade == _shadowCascadeCount - 1 && batch.DistantShadowGeometry is not null && batch.DistantShadowMesh is { };
                var shadowGeometry = useDistantShadowGeometry ? batch.DistantShadowGeometry! : batch.Geometry!;
                var shadowPrimitives = useDistantShadowGeometry ? batch.DistantShadowMesh!.Primitives.Span : batch.Primitives.Span;
                var shadowMaterials = useDistantShadowGeometry ? batch.DistantShadowMesh!.Materials.Span : batch.Materials.Span;
                draws += RecordShadowMeshCommands(shadowGeometry, shadowPrimitives, shadowMaterials,
                    batch.Instances, batchCasters, sceneConstants, batchesInstanced, firstInstance, ref submittedStaticTriangles);
                if (batchesInstanced)
                    firstInstance += batchCasters.Length;
            }
            if (skinnedCasters)
                draws += RecordSkinnedShadowCommands(cascade, false, sceneConstants, ref skinnedFirstInstance);
            if (hasGrass)
                RecordGrassShadowPass(frameSlot, cascade, in sceneConstants, ref draws);
            _vk.CmdEndRendering(_commandBuffer);
            VulkanDynamicRendering.TransitionImageLayout2(
                _vk, _commandBuffer, _shadowMap.Image, ImageAspectFlags.DepthBit,
                ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.ShaderReadOnlyOptimal,
                PipelineStageFlags2.LateFragmentTestsBit,
                PipelineStageFlags2.FragmentShaderBit,
                AccessFlags2.DepthStencilAttachmentWriteBit,
                AccessFlags2.ShaderReadBit,
                baseArrayLayer: (uint)cascade, layerCount: 1);
        }
        LastShadowSubmittedStaticTriangles = submittedStaticTriangles;
        return draws;
    }

    private int RecordLocalShadowAtlasPass(MeshResources? geometry, ReadOnlySpan<ViewportMeshInstance> instances, int localShadowCount,
        bool primaryInstanced, bool batchesInstanced, ref int firstInstance, ref int skinnedFirstInstance, bool skinnedCasters)
    {
        if (localShadowCount <= 0)
            return 0;

        var atlasExtent = new Extent2D(LocalShadowAtlasLayout.AtlasResolution, LocalShadowAtlasLayout.AtlasResolution);
        var shadowSet = _shadowSet;
        var draws = 0;
        long submittedStaticTriangles = LastShadowSubmittedStaticTriangles;

        VulkanDynamicRendering.TransitionImageLayout2(
            _vk!, _commandBuffer, _localShadowAtlas.Image, ImageAspectFlags.DepthBit,
            ImageLayout.ShaderReadOnlyOptimal, ImageLayout.DepthStencilAttachmentOptimal,
            PipelineStageFlags2.FragmentShaderBit,
            PipelineStageFlags2.EarlyFragmentTestsBit | PipelineStageFlags2.LateFragmentTestsBit,
            AccessFlags2.ShaderReadBit,
            AccessFlags2.DepthStencilAttachmentReadBit | AccessFlags2.DepthStencilAttachmentWriteBit);
        VulkanDynamicRendering.BeginDepthRendering(
            _vk!, _commandBuffer, _localShadowAtlas.View, atlasExtent,
            AttachmentLoadOp.Clear, clearDepth: 1f);
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &shadowSet, 0, null);

        for (var slot = 0; slot < localShadowCount; slot++)
        {
            LocalShadowAtlasLayout.GetTilePixelRect(slot, out var tileX, out var tileY, out var tileSize);
            var tileViewport = new Viewport(tileX, tileY, tileSize, tileSize, 0, 1);
            var tileScissor = new Rect2D { Offset = new Offset2D(tileX, tileY), Extent = new Extent2D((uint)tileSize, (uint)tileSize) };
            _vk.CmdSetViewport(_commandBuffer, 0, 1, &tileViewport);
            _vk.CmdSetScissor(_commandBuffer, 0, 1, &tileScissor);

            var sceneConstants = _shadowSceneConstants;
            sceneConstants.ShadowCascade = MaxShadowCascades + slot;

            var primaryCasters = GetPrimarySelectedLocalCasters(slot);
            if (!primaryCasters.IsEmpty)
            {
                draws += RecordShadowMeshCommands(geometry!, _meshPrimitives.Span, _meshMaterials.Span, instances,
                    primaryCasters, sceneConstants, primaryInstanced, firstInstance, ref submittedStaticTriangles);
                if (primaryInstanced)
                    firstInstance += primaryCasters.Length;
            }
            sceneConstants.InstanceEnabled = 1f;
            foreach (var batch in _meshBatches.Values)
            {
                var batchCasters = batch.GetSelectedLocalCasters(slot);
                if (batchCasters.IsEmpty)
                    continue;
                draws += RecordShadowMeshCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                    batch.Instances, batchCasters, sceneConstants, batchesInstanced, firstInstance, ref submittedStaticTriangles);
                if (batchesInstanced)
                    firstInstance += batchCasters.Length;
            }
            if (skinnedCasters)
                draws += RecordSkinnedShadowCommands(slot, true, sceneConstants, ref skinnedFirstInstance);
        }

        _vk.CmdEndRendering(_commandBuffer);
        VulkanDynamicRendering.TransitionImageLayout2(
            _vk, _commandBuffer, _localShadowAtlas.Image, ImageAspectFlags.DepthBit,
            ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.LateFragmentTestsBit,
            PipelineStageFlags2.FragmentShaderBit,
            AccessFlags2.DepthStencilAttachmentWriteBit,
            AccessFlags2.ShaderReadBit);
        LastShadowSubmittedStaticTriangles = submittedStaticTriangles;
        return draws;
    }

    private int RecordShadowMeshCommands(MeshResources geometry, ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<int> casters,
        SceneConstants sceneConstants, bool instanced, int firstInstance, ref long submittedTriangles)
    {
        var opaquePipeline = instanced ? _instancedShadowPipeline : _shadowPipeline;
        var maskedPipeline = instanced ? _instancedMaskedShadowPipeline : _maskedShadowPipeline;
        Pipeline boundPipeline = default;
        VkBuffer* vertexBuffers = stackalloc VkBuffer[2] { geometry.ActiveVertexBuffer, _instanceBuffer.Handle };
        ulong* offsets = stackalloc ulong[2] { 0, 0 };
        _vk!.CmdBindVertexBuffers(_commandBuffer, 0, instanced ? 2u : 1u, vertexBuffers, offsets);
        _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
        var pushStages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit;
        if (instanced)
        {
            _vk.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
            foreach (var primitive in primitives)
            {
                var matIndex = (int)primitive.MaterialIndex;
                var alphaMode = materials[matIndex].AlphaMode;
                if (alphaMode == MaterialAlphaMode.Blend)
                    continue;
                submittedTriangles += (long)(primitive.IndexCount / 3) * casters.Length;
                var isMasked = alphaMode == MaterialAlphaMode.Mask;
                var desired = isMasked ? maskedPipeline : opaquePipeline;
                if (desired.Handle != boundPipeline.Handle)
                {
                    _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, desired);
                    boundPipeline = desired;
                }
                if (isMasked)
                {
                    var descriptor = geometry.MaterialDescriptors[matIndex];
                    _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &descriptor, 0, null);
                }
                _vk.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)casters.Length, primitive.FirstIndex, 0, (uint)firstInstance);
            }
            return primitives.Length;
        }
        foreach (var index in casters)
        {
            ref readonly var instance = ref instances[index];
            var orientation = instance.Orientation;
            sceneConstants.InstancePosition = instance.Position;
            sceneConstants.InstanceOrientation = new Vector4(orientation.X, orientation.Y, orientation.Z, orientation.W);
            sceneConstants.InstanceScale = new Vector4(instance.Scale, 0f);
            _vk.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
            foreach (var primitive in primitives)
            {
                var matIndex = (int)primitive.MaterialIndex;
                var alphaMode = materials[matIndex].AlphaMode;
                if (alphaMode == MaterialAlphaMode.Blend)
                    continue;
                submittedTriangles += primitive.IndexCount / 3;
                var isMasked = alphaMode == MaterialAlphaMode.Mask;
                var desired = isMasked ? maskedPipeline : opaquePipeline;
                if (desired.Handle != boundPipeline.Handle)
                {
                    _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, desired);
                    boundPipeline = desired;
                }
                if (isMasked)
                {
                    var descriptor = geometry.MaterialDescriptors[matIndex];
                    _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &descriptor, 0, null);
                }
                _vk.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, 1, primitive.FirstIndex, 0, 0);
            }
        }
        return primitives.Length * casters.Length;
    }
}
