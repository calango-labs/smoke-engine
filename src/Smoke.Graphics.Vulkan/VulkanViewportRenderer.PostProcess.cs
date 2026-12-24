using Silk.NET.Vulkan;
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

    private readonly VulkanTaaPass _taa = new();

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

    private void CreatePostProcessingResources()
    {
        if (!_computePipelinesCreated)
        {
            _computePost.CreateLayoutsAndPipelines(_pipelineCache, _shaderOverrideDirectory);
            _hiZPyramid.CreatePipeline(_pipelineCache, _shaderOverrideDirectory);
            _gpuCuller.Create(_pipelineCache, _shaderOverrideDirectory);
            _autoExposureLut.Create(_pipelineCache);
            _computePipelinesCreated = true;
        }

        _postHalfExtent = ComputeHalfExtent(_maxRenderExtent);

        _ssaoTargets.Create(_postHalfExtent);
        _bloomPyramid.Create(_postHalfExtent, _hdrFormat);
        _taaTargets.Create(_maxRenderExtent);
        _shadowDescriptors.UpdateReflectionHistory(_taaTargets.GetView(0), _taaTargets.GetView(1));
        _taa.Reset();

        _autoExposureLut.UpdateHdrColorDescriptor(_hdrColorView, _postLayouts.NearestClampSampler);
        _postDescriptors.Create(
            _postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView,
            _autoExposureLut.LutView, _autoExposureLut.LutSampler,
            _autoExposureLut.ExposureBufferHandle, VulkanAutoExposureAndLut.ExposureBufferBytes);
        _postPipelines.Create(_postLayouts, _surfaceFormat);
        if (_cloudDistanceView.Handle == 0)
            _computePost.SetCloudDistance(_postLayouts.NearestClampSampler, _defaultTextures.BlackView, ImageLayout.ShaderReadOnlyOptimal);
        _computePost.CreateDescriptorSets(_postLayouts, _ssaoTargets, _bloomPyramid, _taaTargets, _hdrColorView, _sceneDepthSampledView);
        _hiZPyramid.CreateTargets(_maxRenderExtent, _sceneDepthSampledView);
        _gpuCuller.InvalidateDescriptors();
        _grassPass.InvalidateHiZDescriptors();
        InitializePostImageLayouts();
    }

    private void InitializePostImageLayouts()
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
            var barriers = stackalloc ImageMemoryBarrier2[5];
            barriers[0] = new ImageMemoryBarrier2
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
                Image = _ssaoImageA,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
            };
            barriers[1] = barriers[0] with
            {
                Image = _bloomImage,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, (uint)_bloomMipCount, 0, 1)
            };
            // The TAA history images are sampled before they are first written.
            barriers[2] = barriers[0] with { Image = _taaTargets.GetImage(0), SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1) };
            barriers[3] = barriers[2] with { Image = _taaTargets.GetImage(1) };
            barriers[4] = barriers[0] with { Image = _ssaoTargets.ImageB };
            var dep = new DependencyInfo
            {
                SType = StructureType.DependencyInfo,
                ImageMemoryBarrierCount = 5,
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
            autoExposureActive, ColorGradingLut3DEnabled, ToneMapper);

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
        _cloudPass.DestroyTargets();
        DestroyFogPipelines();
        _hiZPyramid.DestroyTargets();
        _postPipelines.Destroy();
        _postDescriptors.Destroy();
        _bloomPyramid.Destroy();
        _ssaoTargets.Destroy();
        _taaTargets.Destroy();
        _hdrSceneTarget.Destroy();
    }
}
