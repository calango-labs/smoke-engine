using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Volumetric clouds rendered by a compute ray march below the scene resolution with temporal accumulation, blended over the opaque
/// scene by a fullscreen draw. GPU resources exist only once clouds are first drawn.
/// </summary>
internal sealed unsafe class VulkanVolumetricCloudPass(IVulkanPassHost host, int maxFramesInFlight)
{
    private const int BindingCount = 18;
    public const int ShadowSize = 512;
    private const int NoiseCount = VolumetricCloudNoise.TextureCount;
    private const int TargetCount = 5;
    // Targets: scene depth reused for TAA distance, colour history x2, geometry history x2.
    private const int RayDepth = 0, Color = 1, Data = 3;

    /// <summary>Camera of a frame in world metres. The focal scales ride in the w of <see cref="Right"/> and <see cref="Up"/>.</summary>
    internal readonly record struct Camera(Vector3 Eye, Vector4 Right, Vector4 Up, Vector3 Forward);

    [StructLayout(LayoutKind.Sequential)]
    private struct CloudUniforms
    {
        public Vector4 Eye, Right, Up, Forward;
        public Vector4 PrevEye, PrevRight, PrevUp, PrevForward;
        public Vector4 DepthParams, Raster, Scene;
        public Vector4 ExtraLargeNoise, LargeNoise, MediumNoise, SmallNoise;
        public Vector4 AmbientColor, OcclusionColor, AtmosphereColor;
        public Vector4 Shape, Lighting, Layer, Steps, Atmosphere, Resolve, Wind, Counts, ShadowMap, Motion, HighClouds, MapMotion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloudLights
    {
        public Vector4 SunDirection, SunColor;
        public fixed float Points[IVolumetricCloudRenderer.MaximumCloudLights * 8];
        public fixed float Effectors[IVolumetricCloudRenderer.MaximumCloudEffectors * 8];
    }

    private struct Texture
    {
        public Image Image;
        public DeviceMemory Memory;
        public ImageView View;
    }

    private readonly VulkanUniformBufferRing<CloudUniforms> _uniforms = new(host, maxFramesInFlight, "cloud uniforms");
    private readonly VulkanUniformBufferRing<CloudLights> _lights = new(host, maxFramesInFlight, "cloud lights");
    private readonly Texture[] _noise = new Texture[NoiseCount];
    private readonly Texture[] _targets = new Texture[TargetCount];
    private readonly DescriptorSet[] _sets = new DescriptorSet[maxFramesInFlight * 2];
    private CloudLights _lightData;
    private int _pointLightCount;
    private int _effectorCount;
    private VolumetricCloudNoise? _pendingNoise;
    private GpuBuffer _staging;
    private int _uploadSlot = -1;
    private bool _noiseReady;

    private bool _buffersCreated;
    private Sampler _linearRepeat, _linearClamp, _nearestClamp;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _pipelineLayout;
    private DescriptorPool _pool;
    private Pipeline _depthPipeline, _marchPipeline, _compositePipeline, _shadowPipeline;
    private Texture _shadow;
    private Sampler _shadowSampler;
    private bool _shadowInitialized;

    private Extent2D _allocatedRaster;
    private int _divisor;
    private bool _targetsInitialized;
    // A discontinuity must update all four interleave phases together, including lightning flashes.
    internal readonly record struct HistoryState(bool Covered, bool Dense, int Effectors, int Lights, float Floor, float Ceiling, float Radius, float HighAltitude)
    {
        internal HistoryState(in VolumetricCloudSettings settings, int effectors, int lights)
            : this(settings.Coverage > 0, settings.Density > 0, effectors, lights, settings.Floor,
                settings.Ceiling, settings.PlanetRadius,
                settings.HighClouds is { Coverage: > 0, OpticalDepth: > 0 } high ? high.Altitude : 0) { }
    }

    // A cut in the light must refresh every interleaved ray. Small solar motion keeps the accumulated detail.
    internal static bool CompatibleSun(Vector3 previousDirection, Vector3 previousRadiance, in DirectionalLight current)
    {
        if (Vector3.Dot(previousDirection, current.DirectionToLight) < 0.999f)
            return false;
        var radiance = current.Color * current.Intensity;
        var scale = MathF.Max(0.01f, MathF.Max(radiance.LengthSquared(), previousRadiance.LengthSquared()));
        return Vector3.DistanceSquared(previousRadiance, radiance) <= 0.01f * scale;
    }

    private HistoryState? _history;
    private Extent2D _raster;
    private Camera _previousCamera;
    private Vector3 _previousMass;
    private float _previousPeriod;
    private Vector2 _previousWeather;
    private Vector3 _previousMap;
    private float _previousMapPeriod;

    // Use the shortest displacement on the repeating volume, including when the wind crosses a seam.
    internal static Vector3 MassMotion(Vector3 current, Vector3 previous, float period)
    {
        var delta = current - previous;
        return new(MathF.IEEERemainder(delta.X, period), MathF.IEEERemainder(delta.Y, period),
            MathF.IEEERemainder(delta.Z, period));
    }

    private int _parity;
    private int _slot;
    private float _ditherOffset;
    private int _interleave;
    private bool _interleaved;

    public void SetNoise(VolumetricCloudNoise noise)
    {
        if (_noiseReady || _pendingNoise is not null)
            throw new InvalidOperationException("The volumetric cloud noise is already set.");
        noise.Validate();
        _pendingNoise = noise;
    }

    public void SetLights(ReadOnlySpan<VolumetricCloudLight> lights)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lights.Length, IVolumetricCloudRenderer.MaximumCloudLights, nameof(lights));
        fixed (float* data = _lightData.Points)
        {
            var target = (Vector4*)data;
            for (var i = 0; i < lights.Length; i++)
            {
                target[i * 2] = new Vector4(lights[i].Position, MathF.Max(lights[i].Radius, 1e-3f));
                target[i * 2 + 1] = new Vector4(lights[i].Color, lights[i].Intensity);
            }
        }
        _pointLightCount = lights.Length;
    }

    public void SetEffectors(ReadOnlySpan<VolumetricCloudEffector> effectors)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(effectors.Length, IVolumetricCloudRenderer.MaximumCloudEffectors, nameof(effectors));
        fixed (float* data = _lightData.Effectors)
        {
            var target = (Vector4*)data;
            for (var i = 0; i < effectors.Length; i++)
            {
                target[i * 2] = new Vector4(effectors[i].Position, MathF.Max(effectors[i].Radius, 1e-3f));
                target[i * 2 + 1] = new Vector4(effectors[i].Power, 0f, 0f, 0f);
            }
        }
        _effectorCount = effectors.Length;
    }

    public void ResetHistory() => _history = null;

    public bool HasNoise => _noiseReady || _pendingNoise is not null;

    // Query only on demand from diagnostics. Include driver padding, shadow and uploaded noise images.
    internal ulong ImageBytes()
    {
        ulong total = RequiredBytes(_shadow.Image);
        foreach (var target in _targets) total += RequiredBytes(target.Image);
        foreach (var noise in _noise) total += RequiredBytes(noise.Image);
        return total;

        ulong RequiredBytes(Image image)
        {
            if (image.Handle == 0) return 0;
            host.Vk.GetImageMemoryRequirements(host.Device, image, out var requirements);
            return requirements.Size;
        }
    }

    public ImageView ShadowView => _shadow.View;
    public Sampler ShadowSampler => _shadowSampler;
    public uint ShadowResolution { get; private set; }

    /// <summary>
    /// Where the ground shadow map lies: xy its centre in world XZ metres, z one over its extent. It follows the point where the sun
    /// ray from the ground under the camera enters the floor of the layer, snapped to whole texels so the shadows do not crawl as the
    /// camera moves. A camera above the floor looks at ground below it, so the ray starts at the floor there.
    /// </summary>
    public static Vector4 ShadowMapRegion(Vector3 eye, Vector3 toSun, in VolumetricCloudSettings settings)
    {
        var entry = new Vector2(eye.X, eye.Z) + new Vector2(toSun.X, toSun.Z) * ((settings.Floor - MathF.Min(eye.Y, settings.Floor)) / MathF.Max(toSun.Y, 0.05f));
        var texel = settings.ShadowExtent / ShadowSize;
        entry = new Vector2(MathF.Round(entry.X / texel), MathF.Round(entry.Y / texel)) * texel;
        return new Vector4(entry, 1f / settings.ShadowExtent, 0f);
    }

    public void CreateShadowTarget()
    {
        VulkanPostProcessHelpers.CreateImage2D(host, new Extent2D(ShadowSize, ShadowSize), Format.R32Sfloat, 1,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit, ImageAspectFlags.ColorBit,
            out _shadow.Image, out _shadow.Memory, out _shadow.View, "cloud shadow");
        _shadowSampler = CreateSampler(Filter.Linear, SamplerAddressMode.ClampToEdge);
        ShadowResolution = ShadowSize;
    }

    public void RecordShadow(CommandBuffer cmd)
    {
        var vk = host.Vk;
        if (!_shadowInitialized)
        {
            VulkanDynamicRendering.TransitionImageLayout2(vk, cmd, _shadow.Image, ImageAspectFlags.ColorBit,
                ImageLayout.Undefined, ImageLayout.General, PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.ComputeShaderBit,
                AccessFlags2.None, AccessFlags2.ShaderStorageWriteBit);
            _shadowInitialized = true;
        }
        RecordNoiseUpload(cmd);
        // The previous frame's scene may still read the map.
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit);
        var set = _sets[_slot * 2 + _parity];
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _shadowPipeline);
        vk.CmdDispatch(cmd, ShadowSize / 8, ShadowSize / 8, 1);
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
    }

    /// <summary>Red is the distance to the first cloud along each ray in metres, 0 where there is none. Replaced, after a wait for the GPU, when the targets change.</summary>
    public ImageView DistanceView => _targets[RayDepth].View;

    /// <summary>Creates what is missing and writes this frame's uniforms. Returns false when there is no noise to draw with.</summary>
    public bool Prepare(int slot, in VolumetricCloudSettings settings, in VolumetricCloudDrift drift, in DirectionalLight sun,
        in Camera camera, Vector4 projection, float modelScale,
        ImageView sceneDepth, Format colorFormat, SampleCountFlags samples)
    {
        if (!_noiseReady && _pendingNoise is null)
            return false;
        EnsureResources(settings.ResolutionDivisor, sceneDepth, colorFormat, samples);

        _slot = slot;
        _parity ^= 1;
        var scene = host.RenderExtent;
        var raster = Scale(scene, _divisor);
        // Corners of the 2x2 block in the order (0, 0), (1, 1), (1, 0), (0, 1), as 1 + x + 2y.
        _interleave = (_interleave + 1) % 4;
        // Each pixel takes the next offset of the golden-ratio sequence whenever it is marched. With interleaved rays that is every
        // fourth frame, and four steps of 0.618 land 0.472 apart: a pixel would alternate between two offsets and keep their
        // noise as fixed blotches.
        if (!settings.InterleavedRays || _interleave == 0)
            _ditherOffset = (_ditherOffset + 0.618034f) % 1f;
        var upper = settings.HighClouds.GetValueOrDefault();
        var curvature = settings.PlanetRadius > 0 ? 0.5f / settings.PlanetRadius : 0f;
        var state = new HistoryState(in settings, _effectorCount, _pointLightCount);
        var motion = MassMotion(drift.Large, _previousMass, settings.LargeNoiseScale);
        var weather = new Vector2(settings.Coverage, upper.Coverage);
        var mapMotion = MassMotion(drift.ExtraLarge, _previousMap, settings.ExtraLargeNoiseScale);
        mapMotion.Y = 0;
        var historyValid = _history == state && Vector2.DistanceSquared(weather, _previousWeather) < 0.01f
            && CompatibleSun(_lightData.SunDirection.AsVector3(), _lightData.SunColor.AsVector3() * _lightData.SunColor.W, in sun)
            && _previousPeriod == settings.LargeNoiseScale && _previousMapPeriod == settings.ExtraLargeNoiseScale
            && mapMotion.LengthSquared() <= settings.MinStepDistance * settings.MinStepDistance
            && motion.LengthSquared() <= settings.MinStepDistance * settings.MinStepDistance
            && raster.Width == _raster.Width && raster.Height == _raster.Height;
        _interleaved = settings.InterleavedRays && historyValid;
        var phase = _interleaved ? _interleave switch { 0 => 1, 1 => 4, 2 => 2, _ => 3 } : 0;

        // Read only when Eye.W is 1. The history keeps its own size because dynamic render scale changes the raster on the move.
        ref readonly var previous = ref _previousCamera;
        _uniforms.Write(slot, new CloudUniforms
        {
            Eye = new Vector4(camera.Eye, historyValid ? 1f : 0f),
            Right = camera.Right,
            Up = camera.Up,
            Forward = new Vector4(camera.Forward, 0f),
            PrevEye = new Vector4(previous.Eye, _raster.Width),
            PrevRight = previous.Right,
            PrevUp = previous.Up,
            PrevForward = new Vector4(previous.Forward, _raster.Height),
            DepthParams = new Vector4(projection.Z, projection.W, 1f / modelScale, 0f),
            Raster = new Vector4(raster.Width, raster.Height, _allocatedRaster.Width, _allocatedRaster.Height),
            Scene = new Vector4(scene.Width, scene.Height, 0f, 0f),
            ExtraLargeNoise = new Vector4(drift.ExtraLarge, settings.ExtraLargeNoiseScale),
            LargeNoise = new Vector4(drift.Large, settings.LargeNoiseScale),
            MediumNoise = new Vector4(drift.Medium, settings.MediumNoiseScale),
            SmallNoise = new Vector4(drift.Small, settings.SmallNoiseScale),
            AmbientColor = new Vector4(settings.AmbientColor, 0f),
            OcclusionColor = new Vector4(settings.OcclusionColor, settings.OcclusionStrength),
            // The scattering integral does not know the sun and would glow at night.
            AtmosphereColor = new Vector4(settings.AtmosphereColor * sun.Color * MathF.Min(sun.Intensity, 1f), 0f),
            Shape = new Vector4(settings.Coverage, settings.Density, settings.Sharpness, settings.DetailPower),
            Lighting = new Vector4(settings.LightingDensity, settings.LightingSharpness, settings.LightingDistance, settings.Powder),
            Layer = new Vector4(settings.Floor, settings.Ceiling, settings.MinStepDistance, settings.MaxStepDistance),
            Steps = new Vector4(settings.MaxStepCount, settings.MaxLightingSteps, settings.LodBias, _divisor),
            Atmosphere = new Vector4(settings.AtmosphericDensity, settings.FlatHaze, settings.GroundHaze, settings.Anisotropy),
            Resolve = new Vector4(settings.BlurPower, settings.BlurQuality, settings.CurlStrength, settings.AccumulationDecay),
            Wind = new Vector4(drift.WindDirection, settings.WindSweptRange, settings.WindSweptStrength),
            Counts = new Vector4(_pointLightCount, _effectorCount, _ditherOffset, phase),
            ShadowMap = ShadowMapRegion(camera.Eye, sun.DirectionToLight, in settings),
            Motion = new Vector4(motion, curvature),
            HighClouds = new Vector4(upper.Altitude, upper.Coverage, upper.OpticalDepth, 0),
            MapMotion = new Vector4(mapMotion, historyValid && camera == previous &&
                motion == Vector3.Zero && mapMotion == Vector3.Zero ? 1f : 0f)
        });
        _lightData.SunDirection = new Vector4(sun.DirectionToLight, 0f);
        _lightData.SunColor = new Vector4(sun.Color, sun.Intensity);
        _lights.Write(slot, in _lightData);
        _previousCamera = camera;
        _previousMap = drift.ExtraLarge;
        _previousMapPeriod = settings.ExtraLargeNoiseScale;
        _previousWeather = weather;
        _previousMass = drift.Large;
        _previousPeriod = settings.LargeNoiseScale;
        _raster = raster;
        _history = state;
        return true;
    }

    /// <summary>Marches the clouds. The scene depth must be readable by shaders, outside of a render pass.</summary>
    public void RecordMarch(CommandBuffer cmd)
    {
        var vk = host.Vk;
        if (!_targetsInitialized)
        {
            foreach (ref readonly var target in _targets.AsSpan())
                VulkanDynamicRendering.TransitionImageLayout2(vk, cmd, target.Image, ImageAspectFlags.ColorBit,
                    ImageLayout.Undefined, ImageLayout.General, PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.ComputeShaderBit,
                    AccessFlags2.None, AccessFlags2.ShaderStorageWriteBit | AccessFlags2.ShaderSampledReadBit);
            _targetsInitialized = true;
        }
        else
        {
            // The previous frame may still be marching or compositing.
            VulkanDynamicRendering.MemoryBarrier2(vk, cmd,
                PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit, AccessFlags2.ShaderStorageWriteBit,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit | AccessFlags2.ShaderSampledReadBit);
        }

        var set = _sets[_slot * 2 + _parity];
        var groupsX = (_raster.Width + 7) / 8;
        var groupsY = (_raster.Height + 7) / 8;
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _depthPipeline);
        vk.CmdDispatch(cmd, groupsX, groupsY, 1);
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _marchPipeline);
        if (_interleaved)
            vk.CmdDispatch(cmd, (_raster.Width + 15) / 16, (_raster.Height + 15) / 16, 1);
        else
            vk.CmdDispatch(cmd, groupsX, groupsY, 1);
        // The composite reads the clouds, and TAA their distance.
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
    }

    /// <summary>Blends the clouds over the bound colour attachment. Viewport and scissor must already cover the scene.</summary>
    public void RecordComposite(CommandBuffer cmd)
    {
        var set = _sets[_slot * 2 + _parity];
        host.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _compositePipeline);
        host.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &set, 0, null);
        host.Vk.CmdDraw(cmd, 3, 1, 0, 0);
    }

    /// <summary>Releases what depends on the swapchain. The device must be idle.</summary>
    public void DestroyTargets()
    {
        foreach (ref var target in _targets.AsSpan())
            DestroyTexture(ref target);
        if (_compositePipeline.Handle != 0)
            host.Vk.DestroyPipeline(host.Device, _compositePipeline, null);
        _compositePipeline = default;
        _allocatedRaster = default;
        _targetsInitialized = false;
        ResetHistory();
    }

    /// <summary>Releases every pipeline so the next frame loads the shaders again. The device must be idle.</summary>
    public void DestroyPipelines()
    {
        DestroyTargets();
        if (_depthPipeline.Handle != 0) host.Vk.DestroyPipeline(host.Device, _depthPipeline, null);
        if (_marchPipeline.Handle != 0) host.Vk.DestroyPipeline(host.Device, _marchPipeline, null);
        if (_shadowPipeline.Handle != 0) host.Vk.DestroyPipeline(host.Device, _shadowPipeline, null);
        _depthPipeline = default;
        _marchPipeline = default;
        _shadowPipeline = default;
    }

    public void DestroyAll()
    {
        var vk = host.Vk;
        var device = host.Device;
        DestroyPipelines();
        foreach (ref var texture in _noise.AsSpan())
            DestroyTexture(ref texture);
        DestroyTexture(ref _shadow);
        ShadowResolution = 0;
        if (_shadowSampler.Handle != 0) vk.DestroySampler(device, _shadowSampler, null);
        _shadowSampler = default;
        _shadowInitialized = false;
        host.DestroyBuffer(in _staging);
        _staging = default;
        _uploadSlot = -1;
        _noiseReady = false;
        if (!_buffersCreated)
            return;
        _buffersCreated = false;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_pipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _pipelineLayout, null);
        if (_setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        if (_linearRepeat.Handle != 0) vk.DestroySampler(device, _linearRepeat, null);
        if (_linearClamp.Handle != 0) vk.DestroySampler(device, _linearClamp, null);
        if (_nearestClamp.Handle != 0) vk.DestroySampler(device, _nearestClamp, null);
        _pool = default;
        _pipelineLayout = default;
        _setLayout = default;
        _linearRepeat = _linearClamp = _nearestClamp = default;
        _uniforms.Destroy();
        _lights.Destroy();
    }

    private static Extent2D Scale(Extent2D extent, int divisor) =>
        new(Math.Max(1, extent.Width / (uint)divisor), Math.Max(1, extent.Height / (uint)divisor));

    private void EnsureResources(int divisor, ImageView sceneDepth, Format colorFormat, SampleCountFlags samples)
    {
        if (!_buffersCreated)
        {
            _buffersCreated = true;
            _uniforms.Create();
            _lights.Create();
            _linearRepeat = CreateSampler(Filter.Linear, SamplerAddressMode.Repeat);
            _linearClamp = CreateSampler(Filter.Linear, SamplerAddressMode.ClampToEdge);
            _nearestClamp = CreateSampler(Filter.Nearest, SamplerAddressMode.ClampToEdge);
            CreateLayouts();
        }
        if (_pendingNoise is { } noise && _staging.Handle.Handle == 0)
            CreateNoise(noise);
        if (_depthPipeline.Handle == 0)
            _depthPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _pipelineLayout,
                "Smoke.Graphics.Vulkan.Shaders.clouds_depth.comp.spv", "cloud depth");
        if (_shadowPipeline.Handle == 0)
            _shadowPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _pipelineLayout,
                "Smoke.Graphics.Vulkan.Shaders.clouds_shadow.comp.spv", "cloud shadow");
        if (_marchPipeline.Handle == 0)
            _marchPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _pipelineLayout,
                "Smoke.Graphics.Vulkan.Shaders.clouds_march.comp.spv", "cloud march");

        var raster = Scale(host.MaxRenderExtent, divisor);
        if (_allocatedRaster.Width == raster.Width && _allocatedRaster.Height == raster.Height && _divisor == divisor)
            return;
        host.WaitAllInFlightFences("volumetric cloud targets");
        DestroyTargets();
        _divisor = divisor;
        _allocatedRaster = raster;
        for (var i = 0; i < TargetCount; i++)
        {
            var format = i switch
            {
                RayDepth => Format.R32Sfloat,
                < Data => Format.R16G16B16A16Sfloat,
                _ => Format.R32G32B32A32Sfloat
            };
            ref var target = ref _targets[i];
            VulkanPostProcessHelpers.CreateImage2D(host, raster, format, 1, ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit,
                ImageAspectFlags.ColorBit, out target.Image, out target.Memory, out target.View, "cloud target");
        }
        _compositePipeline = CreateCompositePipeline(colorFormat, samples);
        WriteDescriptors(sceneDepth);
    }

    private Sampler CreateSampler(Filter filter, SamplerAddressMode address)
    {
        var info = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = filter,
            MinFilter = filter,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = address,
            AddressModeV = address,
            AddressModeW = address
        };
        VulkanResult.EnsureSuccess(host.Vk.CreateSampler(host.Device, &info, null, out var sampler), "vkCreateSampler(clouds)");
        return sampler;
    }

    private static DescriptorType TypeOf(uint binding) => binding switch
    {
        < 2 => DescriptorType.UniformBuffer,
        < 14 => DescriptorType.CombinedImageSampler,
        _ => DescriptorType.StorageImage
    };

    private void CreateLayouts()
    {
        var vk = host.Vk;
        var bindings = stackalloc DescriptorSetLayoutBinding[BindingCount];
        for (uint i = 0; i < BindingCount; i++)
        {
            var stages = i switch
            {
                <= 2 => ShaderStageFlags.ComputeBit | ShaderStageFlags.FragmentBit,
                12 or 13 => ShaderStageFlags.FragmentBit,
                _ => ShaderStageFlags.ComputeBit
            };
            bindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = TypeOf(i),
                DescriptorCount = 1,
                StageFlags = stages
            };
        }
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = BindingCount,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(host.Device, &setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(clouds)");
        var setLayout = _setLayout;
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(host.Device, &layoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout(clouds)");

        var setCount = (uint)_sets.Length;
        var sizes = stackalloc DescriptorPoolSize[3]
        {
            new DescriptorPoolSize(DescriptorType.UniformBuffer, 2 * setCount),
            new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 12 * setCount),
            new DescriptorPoolSize(DescriptorType.StorageImage, 4 * setCount)
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = setCount,
            PoolSizeCount = 3,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(host.Device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(clouds)");
        var allocateInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 1,
            PSetLayouts = &setLayout
        };
        for (var i = 0; i < _sets.Length; i++)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(host.Device, &allocateInfo, out _sets[i]), "vkAllocateDescriptorSets(clouds)");
    }

    private void WriteDescriptors(ImageView sceneDepth)
    {
        var buffers = stackalloc DescriptorBufferInfo[2];
        var images = stackalloc DescriptorImageInfo[BindingCount];
        var writes = stackalloc WriteDescriptorSet[BindingCount];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            buffers[0] = _uniforms.GetBufferInfo(slot);
            buffers[1] = _lights.GetBufferInfo(slot);
            for (var parity = 0; parity < 2; parity++)
            {
                images[2] = new DescriptorImageInfo(_nearestClamp, sceneDepth, ImageLayout.ShaderReadOnlyOptimal);
                for (var i = 0; i < NoiseCount; i++)
                {
                    var sampler = i == NoiseCount - 1 ? _linearClamp : _linearRepeat;
                    images[3 + i] = new DescriptorImageInfo(sampler, _noise[i].View, ImageLayout.ShaderReadOnlyOptimal);
                }
                // This frame writes the images of its parity and reads the other ones as history.
                images[10] = Target(Color + (parity ^ 1), _nearestClamp);
                images[11] = Target(Data + (parity ^ 1), _nearestClamp);
                images[12] = Target(Color + parity, _linearClamp);
                images[13] = Target(Data + parity, _nearestClamp);
                images[14] = Target(RayDepth, default);
                images[15] = Target(Color + parity, default);
                images[16] = Target(Data + parity, default);
                images[17] = new DescriptorImageInfo(default, _shadow.View, ImageLayout.General);
                for (uint i = 0; i < BindingCount; i++)
                {
                    writes[i] = new WriteDescriptorSet
                    {
                        SType = StructureType.WriteDescriptorSet,
                        DstSet = _sets[slot * 2 + parity],
                        DstBinding = i,
                        DescriptorCount = 1,
                        DescriptorType = TypeOf(i),
                        PBufferInfo = i < 2 ? &buffers[i] : null,
                        PImageInfo = i < 2 ? null : &images[i]
                    };
                }
                host.Vk.UpdateDescriptorSets(host.Device, BindingCount, writes, 0, null);
            }
        }

        DescriptorImageInfo Target(int target, Sampler sampler) => new(sampler, _targets[target].View, ImageLayout.General);
    }

    // A preceding R8 volume may have an odd byte count. RGBA copies need four-byte alignment.
    private static int UploadSize(CloudNoiseTexture texture) => checked(texture.Texels.Length + 3) & ~3;

    private void CreateNoise(VolumetricCloudNoise noise)
    {
        var vk = host.Vk;
        var device = host.Device;
        var bytes = 0;
        for (var i = 0; i < NoiseCount; i++)
            bytes = checked(bytes + UploadSize(noise[i]));
        _staging = new GpuBuffer { ExcludeFromMeshUsage = true };
        host.CreateBuffer((ulong)bytes, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref _staging);
        void* mapped = null;
        VulkanResult.EnsureSuccess(vk.MapMemory(device, _staging.Memory, 0, (ulong)bytes, 0, &mapped), "vkMapMemory(cloud noise)");
        try
        {
            var staging = new Span<byte>(mapped, bytes);
            for (var i = 0; i < NoiseCount; i++)
            {
                var source = noise[i];
                source.Texels.Span.CopyTo(staging);
                staging = staging[UploadSize(source)..];
            }
        }
        finally
        {
            vk.UnmapMemory(device, _staging.Memory);
        }

        for (var i = 0; i < NoiseCount; i++)
        {
            var source = noise[i];
            ref var texture = ref _noise[i];
            VulkanPostProcessHelpers.CreateImage(host, source.Depth == 1 ? ImageType.Type2D : ImageType.Type3D,
                new Extent3D((uint)source.Width, (uint)source.Height, (uint)source.Depth),
                source.Channels == 1 ? Format.R8Unorm : Format.R8G8B8A8Unorm, 1, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit,
                ImageAspectFlags.ColorBit, out texture.Image, out texture.Memory, out texture.View, "cloud noise");
        }
    }

    // Prepare runs after the fence for this slot, even if clouds were switched off after upload.
    public void ReleaseUpload(int slot)
    {
        if (slot != _uploadSlot) return;
        host.DestroyBuffer(in _staging);
        _staging = default;
        _uploadSlot = -1;
    }

    private void RecordNoiseUpload(CommandBuffer cmd)
    {
        if (_pendingNoise is not { } noise) return;
        ulong offset = 0;
        for (var i = 0; i < NoiseCount; i++)
        {
            var source = noise[i];
            VulkanDynamicRendering.TransitionImageLayout2(host.Vk, cmd, _noise[i].Image, ImageAspectFlags.ColorBit,
                ImageLayout.Undefined, ImageLayout.TransferDstOptimal, PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.TransferBit,
                AccessFlags2.None, AccessFlags2.TransferWriteBit);
            var region = new BufferImageCopy
            {
                BufferOffset = offset,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)source.Width, (uint)source.Height, (uint)source.Depth)
            };
            host.Vk.CmdCopyBufferToImage(cmd, _staging.Handle, _noise[i].Image, ImageLayout.TransferDstOptimal, 1, &region);
            VulkanDynamicRendering.TransitionImageLayout2(host.Vk, cmd, _noise[i].Image, ImageAspectFlags.ColorBit,
                ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, PipelineStageFlags2.TransferBit,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.TransferWriteBit, AccessFlags2.ShaderSampledReadBit);
            offset += (ulong)UploadSize(source);
        }
        _pendingNoise = null;
        _noiseReady = true;
        _uploadSlot = _slot;
    }

    private void DestroyTexture(ref Texture texture)
    {
        if (texture.View.Handle != 0) host.Vk.DestroyImageView(host.Device, texture.View, null);
        if (texture.Image.Handle != 0) host.Vk.DestroyImage(host.Device, texture.Image, null);
        if (texture.Memory.Handle != 0) host.Vk.FreeMemory(host.Device, texture.Memory, null);
        texture = default;
    }

    private Pipeline CreateCompositePipeline(Format colorFormat, SampleCountFlags samples)
    {
        var vert = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.fullscreen.vert.spv");
        ShaderModule frag = default;
        try
        {
            frag = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.clouds_composite.frag.spv");
            return VulkanPostProcessPipelines.CreateFullscreenPipeline(host, vert, frag, _pipelineLayout, colorFormat, "clouds",
                samples, new PipelineColorBlendAttachmentState
                {
                    BlendEnable = true,
                    SrcColorBlendFactor = BlendFactor.One,
                    DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                    ColorBlendOp = BlendOp.Add,
                    SrcAlphaBlendFactor = BlendFactor.Zero,
                    DstAlphaBlendFactor = BlendFactor.One,
                    AlphaBlendOp = BlendOp.Add,
                    // Scene alpha carries the rigid motion index read by the temporal resolve.
                    ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit
                });
        }
        finally
        {
            host.Vk.DestroyShaderModule(host.Device, vert, null);
            if (frag.Handle != 0) host.Vk.DestroyShaderModule(host.Device, frag, null);
        }
    }
}
