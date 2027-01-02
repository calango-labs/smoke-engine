using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Platform;
using System.Diagnostics;
using System.Numerics;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Smoke.Graphics.Vulkan;

/// <summary>Owns a Vulkan instance, presentation surface, swapchain, and sample geometry pipeline for one native window.</summary>
public sealed partial class VulkanViewportRenderer : IViewportRenderer, IVulkanPassHost, IViewportShaderHotReload, IPipelineCacheDiagnostics
{
    // The compiler removes these calls when the fog module is excluded.
    partial void InitializeFog();
    partial void SetFogSceneBuffers();
    partial void PrepareVolumetricFog(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection, ref bool active);
    partial void RecordFogVolume();
    partial void RecordFogComposite();
    partial void DestroyFogPipelines();
    partial void DestroyFog();

    // The compiler removes these calls when the clouds module is excluded.
    partial void GetCloudShadowDescriptor(ref DescriptorImageInfo info);
    partial void PrepareVolumetricClouds(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection, ref bool active);
    partial void RecordCloudShadow(bool draw);
    partial void RecordCloudMarch();
    partial void RecordCloudComposite();
    partial void DestroyCloudTargets();
    partial void DestroyCloudPipelines();
    partial void DestroyClouds();
    partial void FillCloudShadowUniforms(Vector3 worldEye, ref Vector4 cloudShadowMap, ref ViewportRainCloud rainCloud, ref float rainCellBase);

    // The compiler removes these calls when the grass module is excluded.
    partial void InitializeGrass();
    partial void CheckGrassActive(ref bool active);
    partial void InvalidateGrassHiZ();
    partial void PrepareAndRecordGrassPlacement(int frameSlot, in Matrix4x4 worldToClip, Vector3 worldEye);
    partial void RecordGrassPass(int frameSlot, in SceneConstants constants, ref int drawCount);
    partial void RecordGrassShadowPass(int frameSlot, int cascade, in SceneConstants constants, ref int draws);
    partial void DestroyGrassPipelines();
    partial void DestroyGrass();

    // The compiler removes these calls when the GPU particles module is excluded.
    partial void CheckGpuParticlesActive(ref bool active, ref bool needsOpaqueDepth);
    partial void PrepareAndRecordGpuParticleSimulation(int frameSlot);
    partial void RecordGpuParticlesPass(int frameSlot, in SceneConstants constants, ref int drawCount);
    partial void DestroyGpuParticlePipelines();
    partial void DestroyGpuParticles();

    private bool IsGrassActive
    {
        get
        {
            var active = false;
            CheckGrassActive(ref active);
            return active;
        }
    }

    private (bool Active, bool NeedsOpaqueDepth) QueryGpuParticlesState()
    {
        var active = false;
        var needsOpaqueDepth = false;
        CheckGpuParticlesActive(ref active, ref needsOpaqueDepth);
        return (active, needsOpaqueDepth);
    }

    private bool _primaryHasSoftParticles;
    private bool _primaryIsPureTranslucent;
    private int _softParticleBatchCount;

    private void AddResidentBatch(MeshBatchHandle handle, MeshBatch batch)
    {
        _meshBatches.Add(handle, batch);
        if (batch.HasSoftParticleMaterial)
            _softParticleBatchCount++;
    }

    /// <summary>
    /// Environment variable that requests (<c>1</c> or <c>true</c>) or declines (<c>0</c> or <c>false</c>) the Khronos
    /// validation layer when the caller passes no explicit choice.
    /// </summary>
    public const string ValidationEnvironmentVariable = "SMOKE_VULKAN_VALIDATION";

    /// <summary>
    /// Environment variable overriding the Vulkan pipeline cache directory, or disabling disk persistence when set to
    /// <c>off</c>, <c>0</c>, or <c>none</c>.
    /// </summary>
    public const string PipelineCacheDirectoryEnvironmentVariable = VulkanPipelineCacheStore.DirectoryEnvironmentVariable;
    private static MeshVertex[] CubeVertices => VulkanSampleCubeMesh.Vertices;
    private static uint[] CubeIndices => VulkanSampleCubeMesh.Indices;
    private readonly VulkanSurfaceTarget _target;
    private readonly IVulkanViewportOverlay? _overlay;
    private readonly VulkanValidationLayer _validation;
    private readonly string? _pipelineCacheDirectory;
    private string? _shaderOverrideDirectory;
    private VulkanCustomMaterialPipelines? _customMaterialPipelines;
    private Vk? _vk;
    private KhrSurface? _surfaceApi;
    private KhrWin32Surface? _win32SurfaceApi;
    private ExtMetalSurface? _metalSurfaceApi;
    private KhrSwapchain? _swapchainApi;
    private Instance _instance;
    private SurfaceKHR _surface;
    private PhysicalDevice _physicalDevice;
    private PhysicalDeviceMemoryProperties _memoryProperties;
    // True on integrated GPUs that expose device-local memory the host can write directly (Apple silicon, most iGPUs).
    private bool _hostWritableDeviceMemory;
    private Device _device;
    private Queue _graphicsQueue;
    private Queue _presentQueue;
    private uint _graphicsQueueFamily;
    private uint _presentQueueFamily;
    private SwapchainKHR _swapchain;
    private Format _surfaceFormat;
    private Extent2D _extent;
    private Extent2D _renderExtent;
    private Extent2D _maxRenderExtent;
    private Extent2D _activeHalfExtent;
    private float _renderScale = 1f;
    private DynamicRenderScaleSettings _dynamicRenderScale;
    private readonly DynamicRenderScaleController _dynamicScaleController = new();
    private ViewportUpscalerMode _upscalerMode = ViewportUpscalerMode.Fsr1;
    private float _upscalerSharpness = 0.5f;
    private (uint Width, uint Height) _swapchainClientSize;
    private bool _swapchainNeedsRecreation = true;
    private Image[] _images = [];
    private ImageView[] _imageViews = [];
    private PipelineCache _pipelineCache;
    private VulkanPipelineCacheIdentity _pipelineCacheIdentity;
    private string? _pipelineCachePath;
    private byte[]? _loadedPipelineCacheHash;
    private long _pipelineCreationTicks;
    private readonly VulkanAsyncPipelineCompiler _asyncPipelineCompiler = new();
    private PipelineLayout _pipelineLayout;
    private Pipeline _prelimPipeline;
    private Pipeline _prelimInstancedPipeline;
    private Pipeline _sceneInstancedSimplePointOpaque;
    private Pipeline _sceneInstancedSimplePointDepthEqual;
    private const int MaxFramesInFlight = 2;
    public const int MaximumMemoryHeaps = VulkanMemoryBudgetTracker.MaximumMemoryHeaps;
    private readonly VulkanGpuTimer _gpuTimer = new(MaxFramesInFlight);
    private readonly VulkanFrameSync _frameSync = new(MaxFramesInFlight);
    private readonly VulkanMemoryBudgetTracker _memoryBudget = new();
    private readonly VulkanSkyPass _skyPass;
    private readonly VulkanDebugDrawPass _debugDrawPass;
    private readonly VulkanFrameReadback _frameReadback;
    private readonly VulkanOverlayPass _overlayPass;
    private readonly VulkanUIMsdfPass _uiMsdfPass;
    private VulkanWorldSpaceUIPass? _worldSpaceUIPass;
    internal bool HasAllocatedWorldSpaceUIPass => _worldSpaceUIPass is not null;
    private readonly VulkanInstanceBuffer _instanceBufferStore;
    private readonly VulkanMappedBufferRing<GpuSkinnedInstance> _skinnedInstanceRing;
    private readonly VulkanMappedBufferRing<Matrix4x4> _paletteRing;
    private readonly VulkanJointPaletteDescriptors _paletteDescriptors;
    private readonly VulkanUniformBufferRing<SceneUniforms> _sceneUniformRing;
    private readonly VulkanMappedBufferRing<LocalLightSsbo> _localLightSsboRing;
    private readonly VulkanMappedBufferRing<ClusterGridSsbo> _clusterGridSsboRing;
    private readonly VulkanMappedBufferRing<float> _rainOcclusionRing;
    private readonly VulkanMappedBufferRing<uint> _waterRippleRing;
    private VulkanMappedBufferRing<Vector4>? _lightProbeVolumeRing;
    private readonly VulkanShadowMapTarget _shadowMap;
    private readonly VulkanLocalShadowAtlas _localShadowAtlas;
    private readonly VulkanIblResources _iblResources;
    private readonly VulkanDeformationLatticeBuffer _deformationLatticeBuffer;
    private readonly VulkanShadowDescriptors _shadowDescriptors;
    private readonly VulkanPostProcessLayouts _postLayouts;
    private readonly VulkanHdrSceneTarget _hdrSceneTarget;
    private VulkanSsaoTargets _ssaoTargets;
    private VulkanTaaTargets _taaTargets;
    private VulkanBloomPyramid _bloomPyramid;
    private VulkanPostProcessDescriptors _postDescriptors;
    private readonly VulkanPostProcessPipelines _postPipelines;
    private readonly VulkanComputePostProcess _computePost;
    private readonly VulkanHiZPyramid _hiZPyramid;
    private readonly VulkanGpuDrivenCuller _gpuCuller;
    private readonly VulkanAutoExposureAndLut _autoExposureLut;
    private readonly VulkanBindlessMaterialTable _bindlessTable;
    private readonly VulkanRenderGraph _renderGraph = new();
    private bool _computePipelinesCreated;
    private readonly VulkanMsaaColorTarget _msaaColorTarget;
    private readonly VulkanDepthBuffer _depthBuffer;
    private readonly VulkanSamplerCache _samplerCache;
    private readonly VulkanDefaultTextures _defaultTextures;
    private readonly VulkanMeshUsageTracker _meshUsage = new();
    private readonly VulkanStagingBufferPool _stagingPool = new();
    private readonly List<GpuBuffer> _stagingEvictScratch = new(16);
    // Shared memory blocks for small staging and device-local geometry buffers (created with the device).
    private VulkanMemoryBlockPool? _memoryBlocks;
    private readonly VulkanPreviewOrbitCamera _previewCamera = new();
    private VulkanPresentedMesh _uploadedMesh;
    private readonly VulkanDeferredDisposalQueue _deferredDisposals = new();
    private readonly Vector4[] _rainCells = new Vector4[ViewportRainCloud.MaxCells];
    private int _rainCellCount;
    private float _rainCellCloudBaseAltitude = 360f;
    private float _rainCellHazeLuminance = 0.2f;

    // Signalled by the most recent runtime upload submission; waited on and reset by UploadGeometry only.
    private Fence _uploadFence;
    private Format _depthFormat => _depthBuffer.Format;
    private Image _depthImage => _depthBuffer.Image;
    private ImageView _depthImageView => _depthBuffer.ImageView;
    private MeshResources? _geometry;
    private bool _primaryMeshEnabled = true;
    private CommandPool _commandPool;
    private readonly CommandBuffer[] _commandBuffers = new CommandBuffer[MaxFramesInFlight];
    private VkSemaphore[] _renderFinishedByImage = [];
    private int _frameIndex;
    private ulong _submittedFrameCounter;
    private CommandBuffer _commandBuffer => _commandBuffers[_frameIndex];
    private bool _disposed;
    private bool _initialized;
    private string _deviceName = "";
    private Version _loaderApiVersion = new(1, 0);
    private Version _requestedApiVersion = VulkanApiVersion.Floor;
    private long _lastFrameTimestamp = Stopwatch.GetTimestamp();
    private ulong _presentedFrameCount;
    private float _sceneTime;
    private float _atmosphereTime;
    private Vector4 _previousWind;
    private ReadOnlyMemory<MeshPrimitive> _meshPrimitives;
    private ReadOnlyMemory<MeshMaterial> _meshMaterials;
    private (MeshData Mesh, ReadOnlyMemory<RgbaTextureImage> Images, ReadOnlyMemory<MeshTexture> Textures)? _pendingMesh;
    private int _requestedMsaaSamples = 1;
    private SampleCountFlags _msaaSamples = SampleCountFlags.Count1Bit;
    private ImageView _msaaColorImageView => _msaaColorTarget.ImageView;
    private bool _demoteToHelperInvocationEnabled;
    private bool _pipelineCreationCacheControlEnabled;
    private bool _multiDrawIndirectEnabled;
    private bool _shaderDrawParametersEnabled;
    private bool _drawIndirectCountEnabled;
    private bool _bindlessDescriptorsEnabled;
    private int _maxBindlessTextures = VulkanBindlessMaterialTable.MaxBindlessTextures;
    private GraphicsHardwareAssessment? _hardwareAssessment;
    private uint _transferQueueFamily;
    private Queue _transferQueue;
    private bool _hasDedicatedTransferQueue;
    private VulkanAsyncTransferQueue? _asyncTransferQueue;
    private bool _hostImageCopySupported;
    private bool _hostImageCopyUseCore14;
    private ImageLayout _hostImageCopyDstLayout;
    private VulkanHostImageCopy? _hostImageCopy;
    private TextureMipStreamingOrchestrator? _mipStreamingOrchestrator;
    private TextureMipStreamingSettings _mipStreaming = TextureMipStreamingSettings.Disabled;
    private StreamableImageBinding[]? _streamableBindings;
    internal bool HasMipStreamingAllocation => _mipStreamingOrchestrator is not null || _streamableBindings is not null;

    /// <param name="validation">
    /// Whether to enable <c>VK_LAYER_KHRONOS_validation</c>. Null defers to <see cref="ValidationEnvironmentVariable"/>,
    /// then to on in Debug builds and off in Release builds. A layer that was asked for but cannot be used is reported
    /// through <see cref="ValidationMessage"/>; a layer that was not asked for is skipped silently.
    /// </param>
    public VulkanViewportRenderer(nint windowHandle, nint moduleHandle,
        IVulkanViewportOverlay? overlay = null, Action<string>? validationMessageHandler = null, bool? validation = null,
        string? pipelineCacheDirectory = null)
        : this(VulkanSurfaceTarget.Win32(windowHandle, moduleHandle), overlay, validationMessageHandler, validation,
            pipelineCacheDirectory)
    {
    }

    /// <inheritdoc cref="VulkanViewportRenderer(nint, nint, IVulkanViewportOverlay?, Action{string}?, bool?, string?)"/>
    public VulkanViewportRenderer(VulkanSurfaceTarget target,
        IVulkanViewportOverlay? overlay = null, Action<string>? validationMessageHandler = null, bool? validation = null,
        string? pipelineCacheDirectory = null)
    {
        _target = target;
        _overlay = overlay;
        _pipelineCacheDirectory = pipelineCacheDirectory;
        _validation = new VulkanValidationLayer(validation, message => ValidationMessage?.Invoke(message));
        _skyPass = new VulkanSkyPass(this);
        _debugDrawPass = new VulkanDebugDrawPass(this, MaxFramesInFlight);
        _frameReadback = new VulkanFrameReadback(this);
        _overlayPass = new VulkanOverlayPass(this, MaxFramesInFlight);
        _uiMsdfPass = new VulkanUIMsdfPass(this, MaxFramesInFlight);
        _instanceBufferStore = new VulkanInstanceBuffer(this, MaxFramesInFlight);
        _skinnedInstanceRing = new VulkanMappedBufferRing<GpuSkinnedInstance>(this, MaxFramesInFlight, BufferUsageFlags.VertexBufferBit, "skinned instances");
        _paletteRing = new VulkanMappedBufferRing<Matrix4x4>(this, MaxFramesInFlight, BufferUsageFlags.StorageBufferBit, "joint palettes");
        _paletteDescriptors = new VulkanJointPaletteDescriptors(this, MaxFramesInFlight);
        _sceneUniformRing = new VulkanUniformBufferRing<SceneUniforms>(this, MaxFramesInFlight, "scene uniforms");
        _localLightSsboRing = new VulkanMappedBufferRing<LocalLightSsbo>(this, MaxFramesInFlight, BufferUsageFlags.StorageBufferBit, "local lights");
        _clusterGridSsboRing = new VulkanMappedBufferRing<ClusterGridSsbo>(this, MaxFramesInFlight, BufferUsageFlags.StorageBufferBit, "cluster grid");
        _rainOcclusionRing = new VulkanMappedBufferRing<float>(this, MaxFramesInFlight, BufferUsageFlags.StorageBufferBit, "rain occlusion");
        _waterRippleRing = new VulkanMappedBufferRing<uint>(this, MaxFramesInFlight, BufferUsageFlags.StorageBufferBit, "water ripples");
        _shadowMap = new VulkanShadowMapTarget(this, MaxShadowCascades);
        _localShadowAtlas = new VulkanLocalShadowAtlas(this);
        _iblResources = new VulkanIblResources(this, MaxFramesInFlight);
        _deformationLatticeBuffer = new VulkanDeformationLatticeBuffer(this, MaxFramesInFlight);
        _shadowDescriptors = new VulkanShadowDescriptors(this, MaxFramesInFlight);
        _postLayouts = new VulkanPostProcessLayouts(this);
        _hdrSceneTarget = new VulkanHdrSceneTarget(this);
        _ssaoTargets = new VulkanSsaoTargets(this);
        _taaTargets = new VulkanTaaTargets(this);
        _bloomPyramid = new VulkanBloomPyramid(this, MaxBloomMips);
        _postDescriptors = new VulkanPostProcessDescriptors(this);
        _postPipelines = new VulkanPostProcessPipelines(this);
        _computePost = new VulkanComputePostProcess(this, MaxBloomMips);
        _hiZPyramid = new VulkanHiZPyramid(this);
        _gpuCuller = new VulkanGpuDrivenCuller(this, MaxFramesInFlight);
        InitializeGrass();
        _autoExposureLut = new VulkanAutoExposureAndLut(this);
        InitializeFog();
        _bindlessTable = new VulkanBindlessMaterialTable(this, MaxFramesInFlight);
        _msaaColorTarget = new VulkanMsaaColorTarget(this);
        _depthBuffer = new VulkanDepthBuffer(this);
        _samplerCache = new VulkanSamplerCache(this);
        _defaultTextures = new VulkanDefaultTextures(this);
        ValidationMessage += validationMessageHandler;
    }

    public string DeviceName => _deviceName;
    private GraphicsDeviceInfo? _selectedDevice;
    public bool ValidationEnabled => _validation.ValidationEnabled;
    public bool DebugUtilsEnabled => _validation.DebugUtilsEnabled;

    public bool SimplifyDistantTerrain { get; set; }
    public bool CullUnexpandedGrassCards { get; set; }
    private ScreenSizeCullingPolicy _screenSizeCulling;
    public ScreenSizeCullingPolicy ScreenSizeCulling
    {
        get => _screenSizeCulling;
        set
        {
            value.Validate();
            _screenSizeCulling = value;
        }
    }
    private float _universalDitherFadeMeters;
    public float UniversalDitherFadeMeters
    {
        get => _universalDitherFadeMeters;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
            _universalDitherFadeMeters = value;
        }
    }
    private AutoExposureSettings _autoExposure = AutoExposureSettings.Disabled;
    public AutoExposureSettings AutoExposure
    {
        get => _autoExposure;
        set
        {
            value.Validate();
            _autoExposure = value;
        }
    }
    public bool ColorGradingLut3DEnabled { get; set; } = true;
    public ToneMapper ToneMapper { get; set; }
    public bool FrontToBackSortingEnabled { get; set; } = true;
    public bool DepthPrePassEnabled { get; set; } = true;
    public bool AsyncPipelineCompilationEnabled { get; set; } = false;
    public bool HostImageCopyEnabled { get; set; } = true;
    public TextureMipStreamingSettings MipStreaming
    {
        get => _mipStreaming;
        set
        {
            if (value.Enabled)
            {
                value.Validate();
                _mipStreamingOrchestrator ??= new TextureMipStreamingOrchestrator();
                _streamableBindings ??= new StreamableImageBinding[TextureMipStreamingOrchestrator.DefaultMaxCapacity];
                if (value.UseDriverMemoryBudget && _device.Handle == 0)
                    _memoryBudget.RequestEnable(_device);
            }
            _mipStreaming = value;
            _mipStreamingOrchestrator?.Configure(in value);
        }
    }
    public bool OcclusionCullingEnabled { get; set; } = false;
    public bool GpuDrivenCullingEnabled { get; set; } = false;

    public bool BindlessDescriptorsSupported => _bindlessDescriptorsEnabled;
    public bool HasDedicatedTransferQueue => _asyncTransferQueue?.IsDedicated == true;
    public bool DrawIndirectCountSupported => _drawIndirectCountEnabled && _multiDrawIndirectEnabled;
    public bool HostImageCopySupported => _hostImageCopy?.IsSupported == true;
    public TextureMipStreamingStats TextureMipStreamingStats => new(
        HostImageCopySupported,
        HostImageCopySupported && HostImageCopyEnabled,
        _hostImageCopy?.HostImageCopyUploads ?? 0,
        _hostImageCopy?.HostImageCopyBytes ?? 0,
        _hostImageCopy?.StagingFallbackUploads ?? 0,
        _hostImageCopy?.StagingFallbackBytes ?? 0,
        _mipStreamingOrchestrator?.TrackedCount ?? 0,
        _mipStreamingOrchestrator?.ResidentMipBytes ?? 0,
        _mipStreamingOrchestrator?.EffectiveVramBudgetBytes ?? 0,
        _mipStreamingOrchestrator?.PromotionCount ?? 0,
        _mipStreamingOrchestrator?.DemotionCount ?? 0);

    public AsyncPipelineCompilationStats AsyncPipelineStats =>
        _asyncPipelineCompiler.GetStats(_pipelineCreationCacheControlEnabled);

    private bool AreDepthPrePassPipelinesReady =>
        _pipelines.SceneDepthOnly.Handle != 0 &&
        _pipelines.SceneInstancedDepthOnly.Handle != 0 &&
        _pipelines.SceneDepthMask.Handle != 0 &&
        _pipelines.SceneInstancedDepthMask.Handle != 0 &&
        _pipelines.SceneDepthEqual.Handle != 0 &&
        _pipelines.SceneInstancedDepthEqual.Handle != 0 &&
        (_skinnedBatches.Count == 0 ||
            (_pipelines.SkinnedDepthOnly.Handle != 0 &&
             _pipelines.SkinnedDepthMask.Handle != 0 &&
             _pipelines.SkinnedDepthEqual.Handle != 0));

    internal uint ReadLastGpuCullIndirectInstanceCount(int batchCommandSlot) =>
        _gpuCuller.ReadLastIndirectInstanceCountForDiagnostics(batchCommandSlot);

    internal uint ReadLastGpuCullDrawCountForDiagnostics(int batchIndex) =>
        _gpuCuller.ReadLastDrawCountForDiagnostics(batchIndex);

    internal Vector4 ReadLastAutoExposureForDiagnostics() => _autoExposureLut.ReadLastExposure();

    internal void ResetAutoExposureForDiagnostics() => _autoExposureLut.ResetExposure();
    public event Action<string>? ValidationMessage;

    /// <summary>
    /// Vulkan major.minor version negotiated for the selected device: the minimum of the instance request, the loader
    /// and the device, at least 1.3. Null until the first frame initializes the device.
    /// </summary>
    public Version? ApiVersion { get; private set; }
    public uint Width => _extent.Width;
    public uint Height => _extent.Height;
    public string? SurfaceFormat => _surfaceFormat == Format.Undefined ? null : _surfaceFormat.ToString();
    public ulong PresentedFrameCount => _presentedFrameCount;
    public string MeshName { get; private set; } = "Rotating Cube (renderer sample)";
    public VulkanPresentedMesh LastPresentedMesh { get; private set; }
    public long LastMeshUploadTicks { get; private set; }
    internal ulong GeometryUploadCount { get; private set; }
    public VulkanMeshResources MeshResourcesUsage => _meshUsage.Snapshot;
    public VulkanPipelineCacheStats PipelineCacheStats { get; private set; }
    PipelineCacheDiagnosticSummary IPipelineCacheDiagnostics.PipelineCacheDiagnostics =>
        new(PipelineCacheStats.LoadedFromDisk, PipelineCacheStats.LoadedBytes, PipelineCacheStats.CachePath, PipelineCacheStats.PipelineCreationTicks);

    /// <summary>
    /// When true (default), prefers Mailbox (tear-free, low-latency) with FIFO fallback.
    /// When false, prefers Immediate (uncapped) with Mailbox/FIFO fallback.
    /// Changes take effect when the swapchain is recreated on the next drawable frame.
    /// </summary>
    public bool VSyncEnabled
    {
        get => _vSyncEnabled;
        set
        {
            if (_vSyncEnabled == value)
                return;
            _vSyncEnabled = value;
            _swapchainNeedsRecreation = true;
        }
    }
    private bool _vSyncEnabled = true;

    public bool SpecularLightingEnabled { get; set; } = true;

    public bool HdrEnabled
    {
        get => _hdrEnabled;
        set
        {
            if (_hdrEnabled == value)
                return;
            _hdrEnabled = value;
            _swapchainNeedsRecreation = true;
        }
    }
    private bool _hdrEnabled = true;

    /// <summary>Optional sky and distance fog for the next frame. Set from the renderer thread.</summary>
    public ViewportAtmosphere? Atmosphere { get; set; }
    public ViewportRainCloud RainCloud { get; set; }

    public void SetRainCells(ReadOnlySpan<Vector4> cells, float cloudBaseAltitudeMeters = 360f, float hazeLuminance = 0.2f)
    {
        _rainCellCount = ViewportRainCloud.CopyClampedCells(cells, _rainCells);
        _rainCellCloudBaseAltitude = float.IsFinite(cloudBaseAltitudeMeters) ? cloudBaseAltitudeMeters : 360f;
        _rainCellHazeLuminance = float.IsFinite(hazeLuminance) ? Math.Clamp(hazeLuminance, 0f, 4f) : 0.2f;
    }

    /// <summary>Requested MSAA sample count (1, 2, 4, or 8). Clamped to the device's supported color and depth limits.</summary>
    public int MsaaSampleCount
    {
        get => _requestedMsaaSamples;
        set
        {
            if (value is not (1 or 2 or 4 or 8))
                throw new ArgumentOutOfRangeException(nameof(value), "MSAA sample count must be 1, 2, 4, or 8.");
            if (_requestedMsaaSamples == value)
                return;
            _requestedMsaaSamples = value;
            _swapchainNeedsRecreation = true;
        }
    }

    /// <summary>
    /// Fraction of the swapchain size the scene renders at, in [<see cref="MinimumRenderScale"/>, 1]. The scene,
    /// ambient occlusion, TAA and bloom run at the reduced size; the final composite upsamples it to the swapchain,
    /// and overlays and UI draw at full size. Changes within <see cref="IVulkanPassHost.MaxRenderExtent"/> apply in place without
    /// recreating swapchain resources.
    /// </summary>
    public float RenderScale
    {
        get => _renderScale;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinite(value);
            var clamped = Math.Clamp(value, MinimumRenderScale, 1f);
            if (_initialized && _extent.Width > 0 && _extent.Height > 0)
            {
                var nextExtent = ComputeScaledExtent(_extent, clamped);
                if (_maxRenderExtent.Width > 0 &&
                    nextExtent.Width <= _maxRenderExtent.Width &&
                    nextExtent.Height <= _maxRenderExtent.Height)
                {
                    if (MathF.Abs(clamped - _renderScale) <= 1e-6f &&
                        nextExtent.Width == _renderExtent.Width &&
                        nextExtent.Height == _renderExtent.Height)
                        return;
                    ApplyRenderScaleInPlace(clamped);
                    return;
                }
            }
            if (MathF.Abs(clamped - _renderScale) <= 1e-6f)
                return;
            _renderScale = clamped;
            _swapchainNeedsRecreation = true;
        }
    }

    public DynamicRenderScaleSettings DynamicRenderScale
    {
        get => _dynamicRenderScale;
        set
        {
            if (_dynamicRenderScale == value)
                return;
            if (value.Enabled)
                value.Validate();
            _dynamicRenderScale = value;
            _dynamicScaleController.Configure(value, _renderScale);
            if (!value.Enabled)
                return;
            var targetScale = _dynamicScaleController.CurrentScale;
            if (_initialized && _extent.Width > 0 && _extent.Height > 0)
            {
                var neededMax = ComputeScaledExtent(_extent, Math.Max(targetScale, value.MaxScale));
                if (_maxRenderExtent.Width == 0 ||
                    neededMax.Width > _maxRenderExtent.Width ||
                    neededMax.Height > _maxRenderExtent.Height)
                {
                    _renderScale = targetScale;
                    _swapchainNeedsRecreation = true;
                }
                else
                {
                    ApplyRenderScaleInPlace(targetScale);
                }
            }
            else
            {
                _renderScale = targetScale;
            }
        }
    }

    public ViewportUpscalerMode UpscalerMode
    {
        get => _upscalerMode;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value));
            _upscalerMode = value;
        }
    }

    public float UpscalerSharpness
    {
        get => _upscalerSharpness;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotNormalized(value);
            _upscalerSharpness = value;
        }
    }

    public DynamicRenderScaleStats DynamicRenderScaleStats =>
        _dynamicRenderScale.Enabled
            ? _dynamicScaleController.Snapshot
            : new DynamicRenderScaleStats(false, _renderScale, _gpuTimer.LastCompletedTiming?.Milliseconds ?? 0, 0, 0);

    public const float MinimumRenderScale = 0.5f;

    /// <summary>Size the scene renders at this frame.</summary>
    public uint RenderWidth => _renderExtent.Width;
    public uint RenderHeight => _renderExtent.Height;
    internal uint MaxRenderWidth => _maxRenderExtent.Width;
    internal uint MaxRenderHeight => _maxRenderExtent.Height;

    private static Extent2D ComputeScaledExtent(Extent2D extent, float scale) => new(
        Math.Max(1u, (uint)MathF.Round(extent.Width * scale)),
        Math.Max(1u, (uint)MathF.Round(extent.Height * scale)));

    private static Extent2D ComputeHalfExtent(Extent2D extent) => new(
        Math.Max(1u, (extent.Width + 1u) / 2u),
        Math.Max(1u, (extent.Height + 1u) / 2u));

    private void ApplyRenderScaleInPlace(float scale)
    {
        _renderScale = Math.Clamp(scale, MinimumRenderScale, 1f);
        _renderExtent = ComputeScaledExtent(_extent, _renderScale);
        _activeHalfExtent = ComputeHalfExtent(_renderExtent);
    }

    /// <summary>Active MSAA sample count negotiated for the current swapchain render pass.</summary>
    public int ActiveMsaaSampleCount => (int)_msaaSamples;

    private bool _frameReadbackSupportProbed;

    /// <summary>Whether the active Vulkan surface supports transferable RGBA8 or BGRA8 frame readback.</summary>
    public bool FrameReadbackSupported
    {
        get
        {
            if (_disposed)
                return false;
            if (_swapchain.Handle != 0 || _frameReadbackSupportProbed)
                return _frameReadback.IsSupported;
            if (_target.Handle == 0)
                return false;

            GetSelectedDevice();
            _frameReadback.IsSupported = VulkanSwapchainManager.TryQueryReadbackSupport(_surfaceApi!, _physicalDevice, _surface);
            _frameReadbackSupportProbed = true;
            return _frameReadback.IsSupported;
        }
    }

    /// <summary>Whether GPU swapchain readback to host memory is enabled.</summary>
    public bool FrameReadbackEnabled
    {
        get => _frameReadback.Enabled;
        set
        {
            if (_frameReadback.Enabled == value)
                return;
            _frameReadback.Enabled = value;
            _swapchainNeedsRecreation = true;
        }
    }

    /// <summary>Returns the current opt-in readback state without blocking the caller.</summary>
    public FrameReadbackState GetFrameReadbackState()
    {
        if (_disposed)
            return default;
        if (_swapchain.Handle == 0 && !_frameReadbackSupportProbed && _target.Handle != 0)
            _ = FrameReadbackSupported;
        return _frameReadback.GetState();
    }

    /// <summary>Requests that the next presented frame be copied to host-visible memory for readback.</summary>
    public void RequestFrameReadback() => _frameReadback.Request();

    /// <summary>Reads back the latest submitted capture in tightly packed RGBA8 format when ready within <paramref name="timeout"/>.</summary>
    public bool TryReadCapturedFrame(out RgbaTextureImage image, TimeSpan timeout = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _frameReadback.TryReadRgba(out image, timeout);
    }

    /// <summary>Reads back the pixels of the last presented frame in tightly packed RGBA8 format.</summary>
    public byte[] ReadPresentedFrameRgba() => _frameReadback.ReadRgba(_presentedFrameCount);

    /// <summary>Encodes and saves the last presented frame to a PNG file using <see cref="PngImageWriter"/>.</summary>
    public void SaveScreenshot(string filePath) => _frameReadback.SavePng(filePath, _presentedFrameCount);

    /// <summary>Replaces the screen-space rectangles, drawn in order over the scene.</summary>
    public void SetOverlayRectangles(ReadOnlyMemory<ViewportOverlayRectangle> rectangles)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loadingOverlaySaved)
            _overlayBeforeLoading = rectangles;
        else
            _overlayPass.SetRectangles(rectangles);
    }

    public void SetUIFontAtlases(MsdfFontAtlasSet atlases)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _uiMsdfPass.SetUIFontAtlases(atlases);
    }

    public void SetUIImage(RgbaTextureImage? image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _uiMsdfPass.SetUIImage(image);
    }

    public void SetUISpriteAtlas(RgbaTextureImage? image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _uiMsdfPass.SetUISpriteAtlas(image);
    }

    public void SetUIDrawList(UIDrawList? drawList)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _uiMsdfPass.SetUIDrawList(drawList);
    }

    public void SetWorldSpaceUISurfaces(ReadOnlySpan<WorldSpaceUISurface> surfaces)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (surfaces.IsEmpty)
        {
            _worldSpaceUIPass?.SetSurfaces(surfaces);
            return;
        }
        _worldSpaceUIPass ??= new VulkanWorldSpaceUIPass(this, _uiMsdfPass, MaxFramesInFlight);
        _worldSpaceUIPass.SetSurfaces(surfaces);
    }

    public void SetDebugDrawList(DebugDrawList? debugDrawList)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _debugDrawPass.SetDebugDrawList(debugDrawList);
    }

    public void ProcessInput(in PointerInput input) => _previewCamera.ProcessInput(in input);

    /// <summary>Opt in to timing subsequent renders. Requires timestamp support on the graphics queue.</summary>
    public bool GpuTimingEnabled { get => _gpuTimer.Enabled; set => _gpuTimer.Enabled = value; }

    /// <summary>The latest timestamp result collected after its graphics fence completed.</summary>
    public VulkanGpuFrameTiming? LastCompletedGpuTiming => _gpuTimer.LastCompletedTiming;

    /// <summary>Waits for the last submitted timing when no further frame will be rendered.</summary>
    public VulkanGpuFrameTiming? CompleteGpuTiming()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gpuTimer.HasPendingWork)
        {
            WaitAllInFlightFences("vkWaitForFences(timestamps)");
            for (var step = 0; step < MaxFramesInFlight; step++)
                _gpuTimer.CollectSlot(_vk!, _device, (_frameIndex + step) % MaxFramesInFlight);
        }
        return _gpuTimer.LastCompletedTiming;
    }

    /// <summary>Requests driver memory budget diagnostics when supported by the selected adapter.</summary>
    public void EnableMemoryBudgetDiagnostics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _memoryBudget.RequestEnable(_device);
    }

    /// <summary>Copies the current heap estimates in Vulkan heap order and returns the number of entries.</summary>
    public int QueryMemoryHeapBudgets(Span<VulkanMemoryHeapBudget> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _memoryBudget.QueryHeapBudgets(_vk!, _physicalDevice, destination);
    }

    public MaterialShaderHandle RegisterMaterialShader(in MaterialShaderDescription description)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _customMaterialPipelines ??= new VulkanCustomMaterialPipelines();
        var handle = _customMaterialPipelines.Register(in description);
        if (_device.Handle != 0 && _pipelineLayout.Handle != 0 && _hdrFormat != Format.Undefined && _depthFormat != Format.Undefined)
        {
            _customMaterialPipelines.TryPrewarm(
                _vk!, _device, _pipelineCache, handle,
                _hdrFormat, _depthFormat, _pipelineLayout, _msaaSamples, _shaderOverrideDirectory);
        }
        return handle;
    }

    public bool UnregisterMaterialShader(MaterialShaderHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!handle.IsValid || _customMaterialPipelines is null)
            return false;
        return _customMaterialPipelines.Unregister(handle, _vk, _device);
    }

    Vk IVulkanPassHost.Vk => _vk!;
    PhysicalDevice IVulkanPassHost.PhysicalDevice => _physicalDevice;
    Device IVulkanPassHost.Device => _device;
    Queue IVulkanPassHost.GraphicsQueue => _graphicsQueue;
    CommandPool IVulkanPassHost.CommandPool => _commandPool;
    PipelineCache IVulkanPassHost.PipelineCache => _pipelineCache;
    PipelineLayout IVulkanPassHost.ScenePipelineLayout => _pipelineLayout;
    Extent2D IVulkanPassHost.Extent => _extent;
    Extent2D IVulkanPassHost.RenderExtent => _renderExtent;
    Extent2D IVulkanPassHost.MaxRenderExtent => _maxRenderExtent;
    Format IVulkanPassHost.SurfaceFormat => _surfaceFormat;
    int IVulkanPassHost.FrameIndex => _frameIndex;
    CommandBuffer IVulkanPassHost.CommandBuffer => _commandBuffer;
    bool IVulkanPassHost.HasMemoryType(MemoryPropertyFlags properties) => HasMemoryType(properties);
    uint IVulkanPassHost.FindMemoryType(uint typeFilter, MemoryPropertyFlags properties) => FindMemoryType(typeFilter, properties);
    void IVulkanPassHost.CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags properties, ref GpuBuffer buffer) =>
        CreateBuffer(size, usage, properties, ref buffer);
    void IVulkanPassHost.DestroyBuffer(in GpuBuffer buffer) => DestroyBuffer(in buffer);
    void IVulkanPassHost.WriteHostBuffer(DeviceMemory memory, ReadOnlySpan<byte> data) => WriteHostBuffer(memory, data);
    void IVulkanPassHost.DestroySampledImage(in SampledImage image) => DestroySampledImage(in image);
    ShaderModule IVulkanPassHost.CreateShaderModule(string resourceName) => CreateShaderModule(resourceName);
    void IVulkanPassHost.WaitAllInFlightFences(string operation) => WaitAllInFlightFences(operation);
    bool IVulkanPassHost.IsFrameSlotCompleted(int frameSlot) =>
        _device.Handle != 0 && _frameSync.IsInFlightFenceSignaled(_vk!, _device, frameSlot);
    bool IVulkanPassHost.WaitForFrameSlot(int frameSlot, ulong timeoutNanoseconds, string operation) =>
        _device.Handle != 0 && _frameSync.WaitForInFlightFence(_vk!, _device, frameSlot, timeoutNanoseconds, operation);

    private static void EnsureSuccess(Result result, string operation) =>
        VulkanResult.EnsureSuccess(result, operation);
}
