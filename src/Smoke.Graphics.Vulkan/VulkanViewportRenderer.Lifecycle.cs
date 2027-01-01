using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using Smoke.Graphics.Abstractions;
using System.Diagnostics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    public GraphicsDeviceInfo GetSelectedDevice()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_selectedDevice is not null)
            return _selectedDevice;

        _vk = VulkanLoader.CreateApi();
        CreateInstance();
        var instanceContext = new LamdaNativeContext(name => (nint)_vk.GetInstanceProcAddr(_instance, name).Handle);
        _validation.AttachMessenger(instanceContext, _instance);
        _surfaceApi = new KhrSurface(instanceContext);
        if (_target.Kind == VulkanSurfaceKind.Metal)
            _metalSurfaceApi = new ExtMetalSurface(instanceContext);
        else
            _win32SurfaceApi = new KhrWin32Surface(instanceContext);
        CreateSurface();
        return _selectedDevice = SelectPhysicalDevice();
    }

    private void Initialize()
    {
        GetSelectedDevice();
        CreateLogicalDevice();
        _hostImageCopy = new VulkanHostImageCopy(
            _vk!, _physicalDevice, _device,
            _hostImageCopySupported, _hostImageCopyUseCore14, _hostImageCopyDstLayout);
        _memoryBlocks = new VulkanMemoryBlockPool(_vk!, _device);
        _asyncTransferQueue = new VulkanAsyncTransferQueue(
            _vk!, _device, _transferQueue, _transferQueueFamily, _hasDedicatedTransferQueue);
        _swapchainApi = new KhrSwapchain(new LamdaNativeContext(name => (nint)_vk!.GetDeviceProcAddr(_device, name).Handle));
        CreateCommandPoolAndBuffer();
        CreatePipelineCache();
        CreateDefaultTextureResources();
        CreateBaseColorLayout();
        CreatePaletteLayout();
        _bindlessTable.Create(_bindlessDescriptorsEnabled, _defaultTextures, _samplerCache.GetOrCreate(default), _maxBindlessTextures);
        CreateShadowResources();
        CreatePostLayouts();
        CreateSceneGeometry();
        if (DeferSceneUploads)
        {
            // The first scene uploads in steps behind a loading screen (see AdvanceSceneLoading) instead of inside this frame.
            foreach (var pair in _meshBatches)
            {
                _loadQueue.Add(pair.Key);
                _deferredMeshBatches.Add(pair.Key, pair.Value);
            }
            _meshBatches.Clear();
            _softParticleBatchCount = 0;
        }
        else
        {
            foreach (var batch in _meshBatches.Values)
                UploadBatch(batch);
        }
        foreach (var batch in _skinnedBatches.Values)
            UploadSkinnedBatch(batch);
        CreateSynchronization();
    }

    private void CreateInstance()
    {
        var validationEnabled = _validation.PrepareForInstance(_vk!);
        List<string> extensionNames =
        [
            KhrSurface.ExtensionName,
            _target.Kind == VulkanSurfaceKind.Metal ? ExtMetalSurface.ExtensionName : KhrWin32Surface.ExtensionName
        ];
        if (_validation.DebugUtilsEnabled)
            extensionNames.Add(VulkanValidationLayer.DebugUtilsExtension);
        var flags = VulkanInstanceExtensions.AddPortability(_vk!, extensionNames);
        using var extensions = new Utf8NameList(extensionNames);
        using var layers = new Utf8NameList(validationEnabled ? [VulkanValidationLayer.LayerName] : []);

        _loaderApiVersion = VulkanApiVersion.GetLoaderVersion(_vk!);
        _requestedApiVersion = VulkanApiVersion.SelectInstanceVersion(_loaderApiVersion);
        var appInfo = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo,
            ApiVersion = VulkanApiVersion.Pack(_requestedApiVersion)
        };
        var debugCreateInfo = _validation.CreateMessengerInfo();
        var createInfo = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            Flags = flags,
            PApplicationInfo = &appInfo,
            PNext = _validation.DebugUtilsEnabled ? &debugCreateInfo : null,
            EnabledExtensionCount = extensions.Count,
            PpEnabledExtensionNames = extensions.Pointer,
            EnabledLayerCount = layers.Count,
            PpEnabledLayerNames = layers.Pointer
        };

        var result = _vk!.CreateInstance(&createInfo, null, out _instance);
        if (result != Result.Success)
        {
            _validation.ReleaseHandleOnFailure();
            EnsureSuccess(result, "vkCreateInstance");
        }
    }

    private void CreateSurface() =>
        _surface = VulkanSurfaceFactory.CreateSurface(_target, _instance, _win32SurfaceApi, _metalSurfaceApi);

    private GraphicsDeviceInfo SelectPhysicalDevice()
    {
        var selected = VulkanPhysicalDeviceSelector.Select(
            _vk!, _instance, _surfaceApi!, _surface, _requestedApiVersion, _loaderApiVersion);
        _physicalDevice = selected.PhysicalDevice;
        _graphicsQueueFamily = selected.GraphicsQueueFamily;
        _presentQueueFamily = selected.PresentQueueFamily;
        _transferQueueFamily = selected.TransferQueueFamily;
        _hasDedicatedTransferQueue = selected.HasDedicatedTransferQueue;
        _gpuTimer.Configure(selected.TimestampValidBits, selected.TimestampPeriod);
        _deviceName = selected.DeviceName;
        ApiVersion = selected.NegotiatedApiVersion;
        _memoryProperties = selected.MemoryProperties;
        _hostWritableDeviceMemory = selected.HostWritableDeviceMemory;
        _anisotropyEnabled = selected.AnisotropyEnabled;
        _maxAnisotropy = selected.MaxAnisotropy;
        _samplerCache.AnisotropyEnabled = _anisotropyEnabled;
        _samplerCache.MaxAnisotropy = _maxAnisotropy;
        _bcCompressionEnabled = selected.BcCompressionEnabled;
        _minUniformBufferOffsetAlignment = selected.MinUniformBufferOffsetAlignment;
        _demoteToHelperInvocationEnabled = selected.DemoteToHelperInvocationEnabled;
        _pipelineCreationCacheControlEnabled = selected.PipelineCreationCacheControlEnabled;
        _multiDrawIndirectEnabled = selected.MultiDrawIndirectEnabled;
        _shaderDrawParametersEnabled = selected.ShaderDrawParametersEnabled;
        _drawIndirectCountEnabled = selected.DrawIndirectCountEnabled;
        _bindlessDescriptorsEnabled = selected.BindlessDescriptorsEnabled;
        _maxBindlessTextures = selected.MaxBindlessTextures;
        _hardwareAssessment = selected.HardwareAssessment;
        _hostImageCopySupported = selected.HostImageCopySupported;
        _hostImageCopyUseCore14 = selected.HostImageCopyUseCore14;
        _hostImageCopyDstLayout = selected.HostImageCopyDstLayout;
        _pipelineCacheIdentity = selected.PipelineCacheIdentity;
        return new GraphicsDeviceInfo(_deviceName, ApiVersion.ToString(), selected.IsDiscrete)
        {
            VendorId = _pipelineCacheIdentity.VendorId,
            DeviceId = _pipelineCacheIdentity.DeviceId,
            DriverVersion = _pipelineCacheIdentity.DriverVersion,
            Capabilities = selected.Capabilities
        };
    }

    private void CreateLogicalDevice() =>
        _device = VulkanDeviceFactory.CreateLogicalDevice(
            _vk!, _physicalDevice, _graphicsQueueFamily, _presentQueueFamily, _transferQueueFamily,
            _anisotropyEnabled, _bcCompressionEnabled, _demoteToHelperInvocationEnabled,
            _pipelineCreationCacheControlEnabled,
            _multiDrawIndirectEnabled, _shaderDrawParametersEnabled,
            _drawIndirectCountEnabled, _bindlessDescriptorsEnabled,
            _hostImageCopySupported, _hostImageCopyUseCore14,
            _memoryBudget,
            out _graphicsQueue, out _presentQueue, out _transferQueue);

    private void CreatePipelineCache()
    {
        var cacheDirectory = VulkanPipelineCacheStore.ResolveDirectory(_pipelineCacheDirectory);
        _pipelineCachePath = cacheDirectory is null
            ? null
            : VulkanPipelineCacheStore.GetCacheFilePath(cacheDirectory, AppDomain.CurrentDomain.FriendlyName, in _pipelineCacheIdentity);

        if (_pipelineCachePath is not null &&
            VulkanPipelineCacheStore.TryLoad(_pipelineCachePath, in _pipelineCacheIdentity, out var payload, out var payloadHash))
        {
            fixed (byte* payloadPointer = payload)
            {
                var seededInfo = new PipelineCacheCreateInfo
                {
                    SType = StructureType.PipelineCacheCreateInfo,
                    InitialDataSize = (nuint)payload.Length,
                    PInitialData = payloadPointer
                };
                if (_vk!.CreatePipelineCache(_device, &seededInfo, null, out _pipelineCache) == Result.Success)
                {
                    _loadedPipelineCacheHash = payloadHash;
                    PipelineCacheStats = new VulkanPipelineCacheStats(
                        LoadedFromDisk: true,
                        LoadedBytes: payload.Length,
                        SavedToDisk: false,
                        SavedBytes: 0,
                        CachePath: _pipelineCachePath,
                        PipelineCreationTicks: _pipelineCreationTicks);
                    return;
                }
            }
            _pipelineCache = default;
        }

        _loadedPipelineCacheHash = null;
        var info = new PipelineCacheCreateInfo { SType = StructureType.PipelineCacheCreateInfo };
        EnsureSuccess(_vk!.CreatePipelineCache(_device, &info, null, out _pipelineCache), "vkCreatePipelineCache");
        PipelineCacheStats = new VulkanPipelineCacheStats(
            LoadedFromDisk: false,
            LoadedBytes: 0,
            SavedToDisk: false,
            SavedBytes: 0,
            CachePath: _pipelineCachePath,
            PipelineCreationTicks: _pipelineCreationTicks);
    }

    private void SavePipelineCache()
    {
        if (_pipelineCache.Handle == 0 || _pipelineCachePath is null)
            return;

        nuint dataSize = 0;
        if (_vk!.GetPipelineCacheData(_device, _pipelineCache, &dataSize, null) != Result.Success ||
            dataSize == 0 ||
            dataSize > (nuint)VulkanPipelineCacheStore.MaxCacheBytes)
        {
            return;
        }

        var buffer = new byte[(int)dataSize];
        fixed (byte* bufferPointer = buffer)
        {
            var result = _vk.GetPipelineCacheData(_device, _pipelineCache, &dataSize, bufferPointer);
            if (result != Result.Success || dataSize == 0 || dataSize > (nuint)buffer.Length)
                return;
        }

        var saved = VulkanPipelineCacheStore.TrySave(
            _pipelineCachePath,
            in _pipelineCacheIdentity,
            buffer.AsSpan(0, (int)dataSize),
            _loadedPipelineCacheHash,
            out _);

        PipelineCacheStats = PipelineCacheStats with
        {
            SavedToDisk = saved,
            SavedBytes = saved ? (int)dataSize : 0
        };
    }

    private void CreateCommandPoolAndBuffer()
    {
        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _graphicsQueueFamily
        };
        EnsureSuccess(_vk!.CreateCommandPool(_device, &poolInfo, null, out _commandPool), "vkCreateCommandPool");
        var allocateInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = MaxFramesInFlight
        };
        fixed (CommandBuffer* buffers = _commandBuffers)
            EnsureSuccess(_vk.AllocateCommandBuffers(_device, &allocateInfo, buffers), "vkAllocateCommandBuffers");
    }

    private void CreateSynchronization() => _frameSync.Create(_vk!, _device);

    private SampleCountFlags SelectMsaaSampleCount(int requested) =>
        _msaaColorTarget.SelectSampleCount(_hdrFormat, requested);

    private void CreateMsaaColorResources() =>
        _msaaColorTarget.Create(_hdrFormat, _msaaSamples);

    private void CreateDepthResources() =>
        _depthBuffer.Create(_msaaSamples);

    private PresentModeKHR SelectPresentMode() =>
        VulkanSurfaceFactory.SelectPresentMode(_surfaceApi!, _physicalDevice, _surface, VSyncEnabled);

    private bool TryRecreateSwapchain(uint width, uint height)
    {
        if (!VulkanSwapchainManager.TryQuerySurfaceSetup(
                _surfaceApi!, _physicalDevice, _surface, width, height,
                out var capabilities, out var extent, out var selectedFormat))
            return false;

        _frameReadback.IsSupported = VulkanSwapchainManager.SupportsFrameReadback(in capabilities, selectedFormat.Format);
        _frameReadbackSupportProbed = true;

        EnsureSuccess(_vk!.DeviceWaitIdle(_device), "vkDeviceWaitIdle(resize)");
        _overlay?.OnSwapchainChanging();
        DestroySwapchainResources();
        _surfaceFormat = selectedFormat.Format;
        _hdrFormat = SelectHdrFormat();
        _extent = extent;
        var maxScale = _dynamicRenderScale.Enabled ? Math.Max(_renderScale, _dynamicRenderScale.MaxScale) : _renderScale;
        _maxRenderExtent = ComputeScaledExtent(extent, Math.Clamp(maxScale, MinimumRenderScale, 1f));
        _renderExtent = ComputeScaledExtent(extent, _renderScale);
        _activeHalfExtent = ComputeHalfExtent(_renderExtent);
        if (_dynamicRenderScale.Enabled)
            _dynamicScaleController.Reset(_renderScale);
        _msaaSamples = SelectMsaaSampleCount(_requestedMsaaSamples);

        _swapchain = VulkanSwapchainManager.CreateSwapchain(
            _swapchainApi!, _device, _surface, in capabilities, in selectedFormat, extent,
            _graphicsQueueFamily, _presentQueueFamily, SelectPresentMode(), FrameReadbackEnabled, out _images);

        _renderFinishedByImage = VulkanSwapchainManager.CreateRenderFinishedSemaphores(_vk!, _device, _images.Length);
        _imageViews = VulkanSwapchainManager.CreateImageViews(_vk!, _device, _images, _surfaceFormat);
        CreateMsaaColorResources();
        CreateDepthResources();
        CreateHdrSceneResources();
        var pipelineStart = Stopwatch.GetTimestamp();
        CreatePipeline();
        CreatePostProcessingResources();
        _pipelineCreationTicks += Stopwatch.GetTimestamp() - pipelineStart;
        PipelineCacheStats = PipelineCacheStats with { PipelineCreationTicks = _pipelineCreationTicks };
        if (_overlay is not null)
        {
            var resources = new VulkanViewportResources(_vk!, _device, _physicalDevice, _graphicsQueue, _commandPool, default, _surfaceFormat, _extent, SampleCountFlags.Count1Bit);
            _overlay.OnSwapchainCreated(resources);
        }
        return true;
    }

    private void CreatePipeline()
    {
        var asyncCompiler = AsyncPipelineCompilationEnabled && _pipelineCreationCacheControlEnabled
            ? _asyncPipelineCompiler
            : null;
        VulkanScenePipelines.Create(
            _vk!, _device, _pipelineCache, asyncCompiler, _hdrFormat, _depthFormat, _msaaSamples,
            _baseColorLayout, _shadowSetLayout, _paletteLayout, _bindlessTable.SetLayout, (uint)sizeof(SceneConstants),
            ref _pipelineLayout, out _prelimPipeline, out _prelimInstancedPipeline,
            out _sceneInstancedSimplePointOpaque, out _sceneInstancedSimplePointDepthEqual,
            ref _pipelines,
            ref _shadowPipeline, ref _maskedShadowPipeline,
            ref _instancedShadowPipeline, ref _instancedMaskedShadowPipeline,
            CreateShadowPipeline, _shaderOverrideDirectory);
        if (_skinnedBatches.Count > 0)
            EnsureSkinnedPipelines();
        if (Atmosphere.HasValue)
            EnsureSkyPipeline();
    }

    private unsafe void EnsureSkyPipeline()
    {
        if (_skyPass.IsPipelineCreated || _device.Handle == 0 || _pipelineLayout.Handle == 0)
            return;
        VulkanScenePipelines.CreateAuxiliaryPipeline(_pipelineLayout, _hdrFormat, _depthFormat, _msaaSamples,
            (template, colorFormat, depthFormat, entryPoint) =>
                _skyPass.CreatePipeline(template, colorFormat, depthFormat, (byte*)entryPoint));
    }

    private unsafe void EnsureDebugDrawPipelines()
    {
        if (_debugDrawPass.IsPipelineCreated || _device.Handle == 0 || _pipelineLayout.Handle == 0)
            return;
        VulkanScenePipelines.CreateAuxiliaryPipeline(_pipelineLayout, _hdrFormat, _depthFormat, _msaaSamples,
            (template, colorFormat, depthFormat, entryPoint) =>
                _debugDrawPass.CreatePipelines(template, colorFormat, depthFormat, (byte*)entryPoint));
    }

    private void EnsureWorldSpaceUIPipelines()
    {
        if (_worldSpaceUIPass is not { IsPipelineCreated: false } pass || _device.Handle == 0)
            return;
        pass.CreatePipelines(_hdrFormat, _depthFormat, _msaaSamples);
    }

    string? IViewportShaderHotReload.DefaultShaderDirectory
    {
        get
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
                {
                    var candidate = Path.Combine(dir.FullName, "src", "Graphics", "Smoke.Graphics.Vulkan", "Shaders");
                    if (Directory.Exists(candidate))
                        return candidate;
                }
            }
            return null;
        }
    }

    bool IViewportShaderHotReload.ReloadShaders(string shaderDirectory)
    {
        if (_disposed || _device.Handle == 0 || string.IsNullOrWhiteSpace(shaderDirectory) || !Directory.Exists(shaderDirectory))
            return false;

        var previous = _shaderOverrideDirectory;
        _shaderOverrideDirectory = shaderDirectory;
        try
        {
            if (_swapchain.Handle == 0 || _extent.Width == 0 || _extent.Height == 0)
                return true;

            EnsureSuccess(_vk!.DeviceWaitIdle(_device), "vkDeviceWaitIdle(shader reload)");
            _asyncPipelineCompiler.CancelAndWait(_vk!, _device);
            DestroyShadowPipelines();
            _customMaterialPipelines?.InvalidatePipelines(_vk, _device);
            DestroyCloudPipelines();
            DestroyFogPipelines();
            VulkanShadowPipelines.Destroy(_vk!, _device, ref _skinnedShadowPipeline);
            VulkanShadowPipelines.Destroy(_vk!, _device, ref _skinnedMaskedShadowPipeline);
            if (_computePipelinesCreated)
            {
                _computePost.DestroyAll();
                _hiZPyramid.DestroyAll();
                _gpuCuller.Destroy();
                _hiZAndCullerPipelinesCreated = false;
                _autoExposureLut.Destroy();
                _computePipelinesCreated = false;
            }
            if (!TryRecreateSwapchain(_extent.Width, _extent.Height))
            {
                _shaderOverrideDirectory = previous;
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            _shaderOverrideDirectory = previous;
            if (_swapchain.Handle != 0 && _extent.Width > 0 && _extent.Height > 0)
            {
                try
                {
                    _ = TryRecreateSwapchain(_extent.Width, _extent.Height);
                }
                catch
                {
                    // Best-effort fallback to previous shaders.
                }
            }
            return false;
        }
    }

    private void DestroySwapchainResources()
    {
        if (_device.Handle == 0)
            return;
        _asyncPipelineCompiler.CancelAndWait(_vk!, _device);
        _frameReadback.ReleaseBuffer();
        DestroyPostProcessingResources();
        _depthBuffer.Destroy();
        _msaaColorTarget.Destroy();
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _prelimPipeline);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _prelimInstancedPipeline);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _sceneInstancedSimplePointOpaque);
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _sceneInstancedSimplePointDepthEqual);
        DestroyScenePipelines();
        _customMaterialPipelines?.InvalidatePipelines(_vk, _device);
        _skyPass.DestroyPipeline();
        _debugDrawPass.DestroyPipelines();
        DestroyGrassPipelines();
        DestroyGpuParticlePipelines();
        _overlayPass.DestroyPipeline();
        _uiMsdfPass.DestroyPipeline();
        _worldSpaceUIPass?.DestroyPipelines();
        VulkanShadowPipelines.Destroy(_vk!, _device, ref _prelimSkinnedPipeline);
        foreach (var imageView in _imageViews)
            _vk!.DestroyImageView(_device, imageView, null);
        _imageViews = [];
        foreach (var semaphore in _renderFinishedByImage)
            _vk!.DestroySemaphore(_device, semaphore, null);
        _renderFinishedByImage = [];
        _images = [];
        if (_swapchain.Handle != 0)
            _swapchainApi!.DestroySwapchain(_device, _swapchain, null);
        _swapchain = default;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_device.Handle != 0)
        {
            _vk!.DeviceWaitIdle(_device);
            for (var slot = 0; slot < MaxFramesInFlight; slot++)
                ReleaseMipStaging(slot);
            ReleaseMeshUploadGroup(_recordingUploads);
            ReleaseMeshUploadGroup(_submittedUploads);
            if (_meshGroupFence.Handle != 0)
                _vk.DestroyFence(_device, _meshGroupFence, null);
            _overlay?.OnSwapchainChanging();
            _overlay?.Dispose();
            DestroySwapchainResources();
            DestroySkinnedPipeline();
            DestroyShadowPipelines();
            _customMaterialPipelines?.Dispose(_vk, _device);
            DestroyClouds();
            DestroyFog();
            if (_computePipelinesCreated)
            {
                _computePost.DestroyAll();
                _hiZPyramid.DestroyAll();
                _gpuCuller.Destroy();
                _hiZAndCullerPipelinesCreated = false;
                _autoExposureLut.Destroy();
                _computePipelinesCreated = false;
            }
            if (_pipelineLayout.Handle != 0)
                _vk.DestroyPipelineLayout(_device, _pipelineLayout, null);
            _pipelineLayout = default;
            SavePipelineCache();
            if (_pipelineCache.Handle != 0)
                _vk.DestroyPipelineCache(_device, _pipelineCache, null);
            _pipelineCache = default;
            FlushDeferredDisposals(forceAll: true);
            _geometry?.Dispose();
            foreach (var batch in _meshBatches.Values)
            {
                batch.MorphState?.Dispose();
                batch.MorphState = null;
                ReleaseBatchGeometry(batch)?.Dispose();
                batch.DistantShadowGeometry?.Dispose();
            }
            foreach (var batch in _deferredMeshBatches.Values)
            {
                batch.MorphState?.Dispose();
                batch.MorphState = null;
                ReleaseBatchGeometry(batch)?.Dispose();
                batch.DistantShadowGeometry?.Dispose();
            }
            foreach (var batch in _skinnedBatches.Values)
            {
                batch.MorphState?.Dispose();
                batch.MorphState = null;
                batch.Geometry?.Dispose();
            }
            DestroyInstanceBuffer();
            _overlayPass.DestroyBuffers();
            _debugDrawPass.DestroyBuffers();
            DestroyGrass();
            DestroyGpuParticles();
            _worldSpaceUIPass?.DestroyResources();
            _uiMsdfPass.DestroyResources();
            DestroySkinningResources();
            DestroyShadowResources();
            DestroyPostLayouts();
            _bindlessTable.Destroy();
            DestroyDefaultTextureResources();
            _gpuTimer.Dispose(_vk, _device);
            if (_baseColorLayout.Handle != 0) _vk.DestroyDescriptorSetLayout(_device, _baseColorLayout, null);
            _frameSync.Destroy(_vk, _device);
            if (_uploadFence.Handle != 0) _vk.DestroyFence(_device, _uploadFence, null);
            if (_commandPool.Handle != 0) _vk.DestroyCommandPool(_device, _commandPool, null);
            DrainStagingPool();
            _memoryBlocks?.Destroy();
            _memoryBlocks = null;
            _asyncTransferQueue?.Destroy();
            _asyncTransferQueue = null;
            _hostImageCopy?.Dispose();
            _hostImageCopy = null;
            _mipStreamingOrchestrator?.Reset();
            if (_streamableBindings is { } streamBindings)
                Array.Clear(streamBindings);
            _vk.DestroyDevice(_device, null);
        }
        _meshBatches.Clear();
        _softParticleBatchCount = 0;
        _deferredMeshBatches.Clear();
        _skinnedBatches.Clear();
        if (_surface.Handle != 0)
            _surfaceApi!.DestroySurface(_instance, _surface, null);
        _validation.Destroy(_instance);
        if (_instance.Handle != 0)
            _vk!.DestroyInstance(_instance, null);
        _swapchainApi?.Dispose();
        _win32SurfaceApi?.Dispose();
        _metalSurfaceApi?.Dispose();
        _surfaceApi?.Dispose();
        _asyncPipelineCompiler.Dispose();
        _vk?.Dispose();
    }
}
