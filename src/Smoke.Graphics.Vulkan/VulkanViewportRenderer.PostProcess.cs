using Silk.NET.Vulkan;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private const int MaxBloomMips = 5;

    /// <summary>Colour grading applied after tone mapping (<see cref="ColorGrade.None"/> disables it).</summary>
    public ColorGrade ColorGrade { get; set; } = ColorGrade.None;

    /// <summary>
    /// Temporal anti-aliasing: the scene is jittered by a sub-pixel offset each frame and resolved against the
    /// reprojected previous result (<c>taa.comp</c>), which steadies thin geometry such as grass. Works on top of MSAA.
    /// </summary>
    public bool TemporalAntiAliasingEnabled { get; set; } = true;

    /// <summary>Screen-space contact shadows from the sun: the length of the ray in metres; 0 turns them off.</summary>
    public float ContactShadowMeters { get; set; } = 0.6f;

    private MotionBlurSettings _motionBlur = MotionBlurSettings.Disabled;
    private DepthOfFieldSettings _depthOfField = DepthOfFieldSettings.Disabled;

    /// <inheritdoc />
    public float MotionBlurSeconds
    {
        get => _motionBlur.IsActive ? _motionBlur.ShutterSeconds * _motionBlur.Intensity : 0f;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
            if (value <= 0f)
            {
                _motionBlur = MotionBlurSettings.Disabled;
                return;
            }
            var maxVel = _motionBlur.MaxVelocityFraction > 0f ? _motionBlur.MaxVelocityFraction : 0.045f;
            var samples = _motionBlur.SampleCount is >= MotionBlurSettings.MinSampleCount and <= MotionBlurSettings.MaxSampleCount
                ? _motionBlur.SampleCount
                : 10;
            _motionBlur = new MotionBlurSettings(Enabled: true, ShutterSeconds: value, Intensity: 1f, MaxVelocityFraction: maxVel, SampleCount: samples);
        }
    }

    /// <inheritdoc />
    public MotionBlurSettings MotionBlur
    {
        get => _motionBlur;
        set
        {
            value.Validate();
            _motionBlur = value;
        }
    }

    /// <inheritdoc />
    public DepthOfFieldSettings DepthOfField
    {
        get => _depthOfField;
        set
        {
            value.Validate();
            _depthOfField = value;
        }
    }

    private float _aerialHaze;

    /// <inheritdoc />
    public float AerialHaze
    {
        get => _aerialHaze;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
            _aerialHaze = value;
        }
    }

    private float _terrainReliefMeters;

    /// <inheritdoc />
    public float TerrainReliefMeters
    {
        get => _terrainReliefMeters;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
            _terrainReliefMeters = value;
        }
    }

    // The resolved MSAA image has lost the motion of each object.
    private bool MotionBlurRequested => _motionBlur.IsActive && _msaaSamples == SampleCountFlags.Count1Bit;

    private readonly VulkanTaaPass _taa = new();
    private VulkanFsrUpscaleTarget? _fsrUpscaleTarget;
    private VulkanDofTarget? _dofTarget;

    internal bool HasFsrUpscaleAllocation => _fsrUpscaleTarget?.IsCreated == true;
    internal bool HasDepthOfFieldAllocation => _dofTarget?.IsCreated == true;
    internal bool HasDepthOfFieldPipeline => _computePost.HasDepthOfFieldPipeline;
    internal bool HasMotionBlurPipeline => _computePost.HasMotionBlurPipeline;

    private Vector4 ContactShadowConstant(Vector3 eye, float modelScale)
    {
        var toSun = _light.DirectionToLight;
        if (ContactShadowMeters <= 0f || toSun.Y < 0.03f || _light.Intensity < 0.05f)
            return Vector4.Zero;
        // The camera basis of viewport.vert: view x is right, y up, z forward.
        var forward = Vector3.Normalize(-eye);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var view = Vector3.Normalize(new Vector3(Vector3.Dot(toSun, right), Vector3.Dot(toSun, up), Vector3.Dot(toSun, forward)));
        return new Vector4(view, ContactShadowMeters * modelScale);
    }

    /// <summary>Enables screen-space crepuscular rays (god rays) toward the primary directional light.</summary>
    public bool LightShaftsEnabled { get; set; } = true;

    public bool PostProcessingEnabled { get; set; } = true;
    public bool AmbientOcclusionEnabled { get; set; } = true;
    public bool BloomEnabled { get; set; } = true;

    /// <summary>
    /// Blurs, darkens and desaturates the scene behind menus (0 = off, 1 = full). While it is above zero
    /// the bloom pyramid runs without its threshold, so it holds a blurred copy of the scene instead of bloom.
    /// </summary>
    public float BackdropBlur { get; set; }

    private Format _hdrFormat = Format.R16G16B16A16Sfloat;
    private ImageView _hdrColorView => _hdrSceneTarget.HdrColorView;
    private ImageView _sceneDepthSampledView => _hdrSceneTarget.SceneDepthSampledView;

    private Extent2D _postHalfExtent;
    private Image _ssaoImageA => _ssaoTargets.ImageA;

    private int _bloomMipCount => _bloomPyramid.MipCount;
    private Image _bloomImage => _bloomPyramid.Image;

    private void CreatePostLayouts() =>
        _postLayouts.Create((uint)sizeof(VulkanPostProcessRecorder.PostConstants));

    private void DestroyPostLayouts() => _postLayouts.Destroy();

    // Single-sample opaque fragments store a transient rigid motion index in HDR alpha.
    internal bool TemporalAARequested => HdrEnabled && TemporalAntiAliasingEnabled && PostProcessingEnabled;

    internal Format SelectHdrFormat() => _hdrEnabled ? Format.R16G16B16A16Sfloat : Format.R8G8B8A8Unorm;

    internal void EnableMotionReadback(System.Reflection.Assembly assembly) => _computePost.EnableMotionReadback(assembly);

    private void CreateHdrSceneResources() =>
        _hdrSceneTarget.CreateImages(_hdrFormat, _depthFormat, _msaaSamples, _depthImage);

    private bool _hiZAndCullerPipelinesCreated;

    private void EnsureHiZAndGpuCuller(bool requireTargets = true)
    {
        if (_device.Handle == 0)
            return;
        if (!_hiZAndCullerPipelinesCreated)
        {
            _hiZPyramid.CreatePipeline(_pipelineCache, _shaderOverrideDirectory);
            _gpuCuller.Create(_pipelineCache, _shaderOverrideDirectory);
            _hiZAndCullerPipelinesCreated = true;
        }
        if (requireTargets && _hiZPyramid.BaseWidth == 0 && _maxRenderExtent.Width > 0 && _maxRenderExtent.Height > 0 && _sceneDepthSampledView.Handle != 0)
        {
            _hiZPyramid.CreateTargets(_maxRenderExtent, _sceneDepthSampledView);
            _gpuCuller.InvalidateDescriptors();
            InvalidateGrassHiZ();
        }
    }

    private void CreatePostProcessingResources()
    {
        var hasAtmo = Atmosphere.HasValue;
        var needSsao = PostProcessingEnabled && hasAtmo && (AmbientOcclusionEnabled || ContactShadowMeters > 0f);
        var needBloom = PostProcessingEnabled && hasAtmo && (BloomEnabled || BackdropBlur > 1e-3f);
        var needTaa = TemporalAARequested && hasAtmo;
        var needMotionBlur = needTaa && MotionBlurRequested;
        var needDof = PostProcessingEnabled && hasAtmo && _depthOfField.Enabled;
        var needAutoExposure = PostProcessingEnabled && _autoExposure.Enabled && hasAtmo;
        var isUpscaling = _renderExtent.Width < _extent.Width || _renderExtent.Height < _extent.Height;
        var needFsrEasu = PostProcessingEnabled && hasAtmo && isUpscaling &&
            _upscalerMode == ViewportUpscalerMode.Fsr1 && _upscalerSharpness > 0f;

        if (!_computePipelinesCreated)
        {
            _computePost.CreateLayoutsAndPipelines(_pipelineCache, _shaderOverrideDirectory);
            _autoExposureLut.Create(_pipelineCache, createAutoExposurePipelines: needAutoExposure);
            _computePipelinesCreated = true;
        }
        else if (needAutoExposure)
        {
            _autoExposureLut.EnsureAutoExposurePipelines(_pipelineCache, _hdrColorView, _postLayouts.NearestClampSampler);
        }
        if (needMotionBlur)
            _computePost.EnsureMotionBlurPipeline(_pipelineCache, _shaderOverrideDirectory);
        if (needDof)
        {
            _computePost.EnsureDepthOfFieldPipeline(_pipelineCache, _shaderOverrideDirectory);
            _dofTarget ??= new VulkanDofTarget(this);
            _dofTarget.Create(_maxRenderExtent);
        }
        if (needFsrEasu)
        {
            _computePost.EnsureFsrEasuPipeline(_pipelineCache, _shaderOverrideDirectory);
            _fsrUpscaleTarget ??= new VulkanFsrUpscaleTarget(this);
            _fsrUpscaleTarget.Create(_extent);
        }

        _postHalfExtent = ComputeHalfExtent(_maxRenderExtent);
        var placeholder = new Extent2D(1u, 1u);

        _ssaoTargets.Create(needSsao ? _postHalfExtent : placeholder);
        _bloomPyramid.Create(needBloom ? _postHalfExtent : placeholder, _hdrFormat);
        _taaTargets.Create(needTaa ? _maxRenderExtent : placeholder, needMotionBlur ? _maxRenderExtent : placeholder);
        _shadowDescriptors.UpdateReflectionHistory(_taaTargets.GetView(0), _taaTargets.GetView(1));
        _taa.Reset();

        var fsrView = _fsrUpscaleTarget?.View ?? default;
        var dofView = _dofTarget?.View ?? default;
        _autoExposureLut.UpdateHdrColorDescriptor(_hdrColorView, _postLayouts.NearestClampSampler);
        _postDescriptors.Create(
            _postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView,
            _autoExposureLut.LutView, _autoExposureLut.LutSampler,
            _autoExposureLut.ExposureBufferHandle, VulkanAutoExposureAndLut.ExposureBufferBytes, fsrView, dofView);
        _postPipelines.Create(_postLayouts, _surfaceFormat);
        // TAA binding 5 needs a valid sampler even in builds without volumetric clouds.
        _computePost.SetCloudDistance(_postLayouts.NearestClampSampler, _defaultTextures.BlackView, ImageLayout.ShaderReadOnlyOptimal);
        _computePost.CreateDescriptorSets(_postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView, fsrView, dofView);
        if (GpuDrivenCullingEnabled || IsGrassActive || _hiZAndCullerPipelinesCreated)
        {
            EnsureHiZAndGpuCuller(requireTargets: false);
            _hiZPyramid.CreateTargets(_maxRenderExtent, _sceneDepthSampledView);
            _gpuCuller.InvalidateDescriptors();
            InvalidateGrassHiZ();
        }
        InitializePostImageLayouts(ssao: true, bloom: true, taa: true, fsrEasu: needFsrEasu, dof: needDof);
    }

    private void EnsurePostProcessTargetsForFrame(bool needSsao, bool needBloom, bool needTaa, bool needAutoExposure, bool needFsrEasu = false, bool needDof = false)
    {
        if (needAutoExposure)
            _autoExposureLut.EnsureAutoExposurePipelines(_pipelineCache, _hdrColorView, _postLayouts.NearestClampSampler);
        if (needTaa && MotionBlurRequested)
            _computePost.EnsureMotionBlurPipeline(_pipelineCache, _shaderOverrideDirectory);
        if (needDof)
            _computePost.EnsureDepthOfFieldPipeline(_pipelineCache, _shaderOverrideDirectory);
        if (needFsrEasu)
            _computePost.EnsureFsrEasuPipeline(_pipelineCache, _shaderOverrideDirectory);

        var upgradeSsao = needSsao &&
            (_ssaoTargets.CurrentExtent.Width < _postHalfExtent.Width || _ssaoTargets.CurrentExtent.Height < _postHalfExtent.Height);
        var upgradeBloom = needBloom &&
            (_bloomPyramid.CurrentExtent.Width < _postHalfExtent.Width || _bloomPyramid.CurrentExtent.Height < _postHalfExtent.Height);
        var upgradeTaa = needTaa &&
            (_taaTargets.CurrentExtent.Width < _maxRenderExtent.Width || _taaTargets.CurrentExtent.Height < _maxRenderExtent.Height
             || (MotionBlurRequested && (_taaTargets.MotionBlurExtent.Width < _maxRenderExtent.Width || _taaTargets.MotionBlurExtent.Height < _maxRenderExtent.Height)));
        var upgradeFsr = needFsrEasu &&
            (_fsrUpscaleTarget is not { IsCreated: true } fsr || fsr.CurrentExtent.Width < _extent.Width || fsr.CurrentExtent.Height < _extent.Height);
        var upgradeDof = needDof &&
            (_dofTarget is not { IsCreated: true } dof || dof.CurrentExtent.Width < _maxRenderExtent.Width || dof.CurrentExtent.Height < _maxRenderExtent.Height);
        if (!upgradeSsao && !upgradeBloom && !upgradeTaa && !upgradeFsr && !upgradeDof)
            return;

        EnsureSuccess(_vk!.DeviceWaitIdle(_device), "vkDeviceWaitIdle(post target upgrade)");
        _postDescriptors.Destroy();
        if (upgradeSsao)
        {
            _ssaoTargets.Destroy();
            _ssaoTargets.Create(_postHalfExtent);
        }
        if (upgradeBloom)
        {
            _bloomPyramid.Destroy();
            _bloomPyramid.Create(_postHalfExtent, _hdrFormat);
        }
        if (upgradeTaa)
        {
            _taaTargets.Destroy();
            _taaTargets.Create(_maxRenderExtent, MotionBlurRequested ? _maxRenderExtent : new Extent2D(1u, 1u));
            _shadowDescriptors.UpdateReflectionHistory(_taaTargets.GetView(0), _taaTargets.GetView(1));
            _taa.Reset();
        }
        if (upgradeFsr)
        {
            _fsrUpscaleTarget ??= new VulkanFsrUpscaleTarget(this);
            _fsrUpscaleTarget.Destroy();
            _fsrUpscaleTarget.Create(_extent);
        }
        if (upgradeDof)
        {
            _dofTarget ??= new VulkanDofTarget(this);
            _dofTarget.Destroy();
            _dofTarget.Create(_maxRenderExtent);
        }
        var fsrView = _fsrUpscaleTarget?.View ?? default;
        var dofView = _dofTarget?.View ?? default;
        _postDescriptors.Create(
            _postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView,
            _autoExposureLut.LutView, _autoExposureLut.LutSampler,
            _autoExposureLut.ExposureBufferHandle, VulkanAutoExposureAndLut.ExposureBufferBytes, fsrView, dofView);
        _computePost.CreateDescriptorSets(_postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView, fsrView, dofView);
        InitializePostImageLayouts(upgradeSsao, upgradeBloom, upgradeTaa, upgradeFsr, upgradeDof);
    }

    private void InitializePostImageLayouts(bool ssao, bool bloom, bool taa, bool fsrEasu = false, bool dof = false)
    {
        var allocateInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        EnsureSuccess(_vk!.AllocateCommandBuffers(_device, &allocateInfo, out var command), "vkAllocateCommandBuffers(post layout)");
        try
        {
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            EnsureSuccess(_vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(post layout)");
            var barriers = stackalloc ImageMemoryBarrier2[5 + VulkanTaaTargets.Count];
            var count = 0;
            var barrier = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.TopOfPipeBit,
                SrcAccessMask = AccessFlags2.None,
                DstStageMask = PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit,
                DstAccessMask = AccessFlags2.ShaderReadBit,
                OldLayout = ImageLayout.Undefined,
                NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
            };
            if (ssao)
            {
                barriers[count++] = barrier with { Image = _ssaoImageA };
                barriers[count++] = barrier with { Image = _ssaoTargets.ImageB };
            }
            if (bloom)
            {
                barriers[count++] = barrier with
                {
                    Image = _bloomImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, (uint)_bloomMipCount, 0, 1)
                };
            }
            // Transitioning from Undefined discards history, so only transition new TAA images.
            if (taa)
            {
                for (var k = 0; k < VulkanTaaTargets.Count; k++)
                    barriers[count++] = barrier with { Image = _taaTargets.GetImage(k) };
            }
            if (fsrEasu && _fsrUpscaleTarget is { IsCreated: true } fsrTarget)
                barriers[count++] = barrier with { Image = fsrTarget.Image };
            if (dof && _dofTarget is { IsCreated: true } dofTarget)
                barriers[count++] = barrier with { Image = dofTarget.Image };
            var dep = new DependencyInfo
            {
                SType = StructureType.DependencyInfo,
                ImageMemoryBarrierCount = (uint)count,
                PImageMemoryBarriers = barriers
            };
            _vk.CmdPipelineBarrier2(command, &dep);
            EnsureSuccess(_vk.EndCommandBuffer(command), "vkEndCommandBuffer(post layout)");
            var submitInfo = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &command };
            EnsureSuccess(_vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, default), "vkQueueSubmit(post layout)");
            EnsureSuccess(_vk.QueueWaitIdle(_graphicsQueue), "vkQueueWaitIdle(post layout)");
        }
        finally
        {
            _vk.FreeCommandBuffers(_device, _commandPool, 1, &command);
        }
    }

    private void RecordPostProcessing(ViewportAtmosphere? atmosphere, Vector3 eye, Vector4 projection, float modelScale,
        float farPlane, uint imageIndex, uint overlayRectangleCount, uint uiQuadCount, float yaw, float pitch, float distance,
        TimeSpan elapsed, int drawCount)
    {
        if (PostProcessingEnabled && ColorGradingLut3DEnabled && !ColorGrade.IsIdentity)
            _autoExposureLut.EnsureLutUploaded(_commandBuffer, ColorGrade);

        var autoExposureActive = PostProcessingEnabled && _autoExposure.Enabled && atmosphere is { ToneMappingEnabled: true };
        if (autoExposureActive)
        {
            var deltaSeconds = Math.Clamp((float)elapsed.TotalSeconds, 1f / 240f, 0.25f);
            _autoExposureLut.RecordAutoExposure(_commandBuffer, _renderExtent, _maxRenderExtent, in _autoExposure, deltaSeconds);
        }

        var ctx = new VulkanPostProcessRecorder.RecordContext(
            atmosphere, _light, eye, projection, modelScale, farPlane,
            PostProcessingEnabled, AmbientOcclusionEnabled, BloomEnabled, LightShaftsEnabled, BackdropBlur,
            _activeHalfExtent, _postHalfExtent, _images[imageIndex], _imageViews[imageIndex],
            overlayRectangleCount, uiQuadCount, _deviceName, MeshName, yaw, pitch, distance, ApiVersion, elapsed, drawCount,
            _taa.Resolve(eye, modelScale, projection, _renderExtent, _maxRenderExtent), ContactShadowConstant(eye, modelScale),
            ColorGrade, _upscalerMode, _upscalerSharpness,
            autoExposureActive, ColorGradingLut3DEnabled, ToneMapper,
            MotionBlurRequested ? _motionBlur.ComputeEffectiveShutterScale((float)elapsed.TotalSeconds) : 0f,
            _motionBlur,
            _depthOfField,
            _fsrUpscaleTarget?.Image ?? default,
            _dofTarget?.Image ?? default);

        var sampledDepthImage = _msaaSamples != SampleCountFlags.Count1Bit ? _hdrSceneTarget.ResolvedDepthImage : _depthImage;
        VulkanPostProcessRecorder.Record(
            this, in ctx, _postLayouts, _postPipelines, _postDescriptors, _ssaoTargets, _bloomPyramid, _taaTargets,
            _overlayPass, _uiMsdfPass, _overlay,
            _computePost, sampledDepthImage, _hdrSceneTarget.HdrColorImage);
        _taa.EndFrame(eye, modelScale, projection, _renderExtent, _maxRenderExtent);
    }

    private void DestroyPostProcessingResources()
    {
        _computePost.DestroyDescriptorPool();
        DestroyCloudTargets();
        DestroyFogPipelines();
        _hiZPyramid.DestroyTargets();
        _postPipelines.Destroy();
        _postDescriptors.Destroy();
        _bloomPyramid.Destroy();
        _ssaoTargets.Destroy();
        _taaTargets.Destroy();
        _fsrUpscaleTarget?.Destroy();
        _dofTarget?.Destroy();
        _hdrSceneTarget.Destroy();
    }
}
