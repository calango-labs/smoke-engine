using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Numerics;
using Semaphore = Silk.NET.Vulkan.Semaphore;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private void CopyOpaqueImage(Image source, Image target, ImageAspectFlags aspect)
    {
        var layers = new ImageSubresourceLayers(aspect, 0, 0, 1);
        var region = new ImageCopy
        {
            SrcSubresource = layers, DstSubresource = layers,
            Extent = new Extent3D(_renderExtent.Width, _renderExtent.Height, 1)
        };
        _vk!.CmdCopyImage(_commandBuffer, source, ImageLayout.TransferSrcOptimal,
            target, ImageLayout.TransferDstOptimal, 1, &region);
    }

    public void RenderFrame(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width == 0 || height == 0)
            return;

        if (!_initialized)
        {
            Initialize();
            _initialized = true;
        }
        var size = (width, height);
        if (_swapchainNeedsRecreation || size != _swapchainClientSize)
        {
            _swapchainNeedsRecreation = !TryRecreateSwapchain(width, height);
            if (_swapchainNeedsRecreation)
                return;
            _swapchainClientSize = size;
        }

        _loadingFrame = DeferSceneUploads && (_externalLoading || _loadIndex < _loadQueue.Count);
        if (_loadingFrame)
            AdvanceSceneLoading();
        else if (ValidationEnabled)
            ReportIgnoredSettings();
        DrawFrame();
        if (_loadingFrame && !_externalLoading && _loadIndex >= _loadQueue.Count)
            FinishSceneLoading();
    }

    private void DrawFrame()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastFrameTimestamp, now);
        _lastFrameTimestamp = now;
        _sceneTime = (_sceneTime + (float)elapsed.TotalSeconds) % MathF.Tau;
        _atmosphereTime = (_atmosphereTime + (float)elapsed.TotalSeconds) % 3600f;
        var frameSlot = _frameIndex;
        var inFlightFence = _frameSync.GetInFlightFence(frameSlot);
        var imageAvailableSemaphore = _frameSync.GetImageAvailableSemaphore(frameSlot);
        var timeFrameWaits = FrameWaitTimingEnabled;
        var fenceStart = timeFrameWaits ? Stopwatch.GetTimestamp() : 0;
        EnsureSuccess(_vk!.WaitForFences(_device, 1, &inFlightFence, true, ulong.MaxValue), "vkWaitForFences");
        _frameReadback.BeginFrameSlot(frameSlot);
        var fenceWaitTicks = timeFrameWaits ? Stopwatch.GetTimestamp() - fenceStart : 0;
        FlushDeferredDisposals();
        if (_morphBatchCount > 0)
            UpdateMorphBatchesForFrame(frameSlot);
        ReleaseMipStaging(frameSlot);
        _asyncPipelineCompiler.PollCompleted(_vk!, _device, _pipelineCache, this);
        _gpuTimer.CollectSlot(_vk!, _device, frameSlot);
        if (_dynamicRenderScale.Enabled && _gpuTimer.LastCompletedTiming is { } completedGpuTiming)
        {
            var viewportTiming = new ViewportGpuFrameTiming(
                completedGpuTiming.Present,
                completedGpuTiming.Milliseconds,
                completedGpuTiming.ShadowMilliseconds,
                completedGpuTiming.SceneMilliseconds);
            if (_dynamicScaleController.Update(viewportTiming, out var nextScale))
                ApplyRenderScaleInPlace(nextScale);
        }
        var overlayRectangleCount = _overlayPass.Prepare();
        var uiQuadCount = _loadingFrame ? 0u : _uiMsdfPass.Prepare();
        var worldSpaceUIQuadCount = !_loadingFrame && _worldSpaceUIPass is { HasSurfaces: true }
            ? _worldSpaceUIPass.Prepare()
            : 0u;
        uint debugDepthVerts = 0;
        uint debugOverlayVerts = 0;
        if (!_loadingFrame)
            _debugDrawPass.Prepare(out debugDepthVerts, out debugOverlayVerts);
        var recordGpuTiming = (_gpuTimer.Enabled || _dynamicRenderScale.Enabled) && _gpuTimer.IsSupported;
        if (recordGpuTiming)
            _gpuTimer.EnsurePoolCreated(_vk!, _device);
        uint imageIndex = 0;
        var acquireStart = timeFrameWaits ? Stopwatch.GetTimestamp() : 0;
        var acquireResult = _swapchainApi!.AcquireNextImage(_device, _swapchain, ulong.MaxValue, imageAvailableSemaphore, default, ref imageIndex);
        var acquireTicks = timeFrameWaits ? Stopwatch.GetTimestamp() - acquireStart : 0;
        if (acquireResult == Result.ErrorOutOfDateKhr)
        {
            _swapchainNeedsRecreation = true;
            return;
        }
        if (acquireResult != Result.Success && acquireResult != Result.SuboptimalKhr)
            EnsureSuccess(acquireResult, "vkAcquireNextImageKHR");

        // The loading screen shows the sky and a progress bar only.
        ReadOnlySpan<ViewportMeshInstance> instances = _primaryMeshEnabled && !_loadingFrame ? _meshInstances ?? IdentityMeshInstances : [];
        var hasDebugLines = !_loadingFrame && (debugDepthVerts > 0 || debugOverlayVerts > 0);
        var hasWorldSpaceUI = !_loadingFrame && worldSpaceUIQuadCount > 0;
        var view = CreateFrameView(needsWorldToClip: hasDebugLines || hasWorldSpaceUI);
        var sceneConstants = view.Scene;
        var eye = view.Eye;
        var worldEye = view.WorldEye;
        var worldToClip = view.WorldToClip;
        var modelScale = sceneConstants.ModelScale;
        var useGpuCull = view.UseGpuCull;

        var selectionStart = Stopwatch.GetTimestamp();
        var selection = SelectFrameInstances(instances, in view);
        var selectionTicks = Stopwatch.GetTimestamp() - selectionStart;
        var visibleCount = selection.VisibleCount;
        var visibleInstances = _visibleInstances.AsSpan(0, visibleCount);
        var skinnedVisible = selection.SkinnedVisible;
        var packedCount = selection.PackedCount;
        var opacityContext = selection.OpacityContext;
        var instancingEnabled = GpuInstancingEnabled;
        var instanced = instancingEnabled && _meshInstances is not null;

        if (useGpuCull || IsGrassActive)
            EnsureHiZAndGpuCuller();
        if (skinnedVisible != 0 || _skinnedBatches.Count > 0)
            EnsureSkinnedPipelines();
        if (useGpuCull)
            EnqueueGpuCulling(frameSlot, instances, in view, ref selection);

        // Shadow casters keep the color pass's visibility flags and draw distances but use each cascade's light volume
        // instead of the camera frustum, so off-screen poses still cast onto visible receivers.
        var shadowStart = Stopwatch.GetTimestamp();
        var atmosphere = Atmosphere;
        var uniforms = default(SceneUniforms);
        var rainCloud = RainCloud;
        // The wind runs on the frame clock the sky uses (accumulated frame time, looping every hour to keep float precision in
        // the shader; the noise scroll tolerates the wrap).
        var windDirection = WindDirection.LengthSquared() > 1e-6f ? Vector2.Normalize(WindDirection) : Vector2.UnitX;
        uniforms.Wind = new Vector4(windDirection, _atmosphereTime, Math.Clamp(WindStrength, 0f, 1f));
        _computePost.SingleSample = _msaaSamples == SampleCountFlags.Count1Bit;
        _taa.BeginFrame(TemporalAARequested && atmosphere is not null && _computePost.IsReady,
            _renderExtent, sceneConstants.ModelCenter);
        // New history images drop the old history, so replace them before the uniforms refer to it.
        var needPostAtmo = atmosphere.HasValue && PostProcessingEnabled;
        var isUpscaling = _renderExtent.Width < _extent.Width || _renderExtent.Height < _extent.Height;
        var needFsrEasu = needPostAtmo && isUpscaling &&
            _upscalerMode == ViewportUpscalerMode.Fsr1 && _upscalerSharpness > 0f;
        EnsurePostProcessTargetsForFrame(
            needSsao: needPostAtmo && (AmbientOcclusionEnabled || ContactShadowMeters > 0f),
            needBloom: needPostAtmo && (BloomEnabled || BackdropBlur > 1e-3f),
            needTaa: _taa.Active,
            needAutoExposure: needPostAtmo && _autoExposure.Enabled,
            needFsrEasu: needFsrEasu,
            needDof: needPostAtmo && _depthOfField.Enabled);
        _shadowDescriptors.BindReflectionHistory(_taaTargets.GetView(0), _taaTargets.GetView(1));
        uniforms.Wave0 = Swell.First;
        uniforms.Wave1 = Swell.Second;
        uniforms.Wave2 = Swell.Third;
        uniforms.Wave3 = Swell.Fourth;
        uniforms.Ripple0 = Swell.Ripple0;
        uniforms.Ripple1 = Swell.Ripple1;
        uniforms.Ripple2 = Swell.Ripple2;
        uniforms.Ripple3 = Swell.Ripple3;
        var (gpuParticlesActive, gpuParticlesNeedOpaqueDepth) = QueryGpuParticlesState();
        var hasGpuParticles = gpuParticlesActive && !_loadingFrame;
        bool refract = NeedsOpaqueSceneSnapshot(
            Swell.Refraction,
            selection.VisibleWater,
            _customMaterialPipelines?.HasOpaqueSceneReader == true,
            hasGpuParticles && gpuParticlesNeedOpaqueDepth,
            _primaryHasSoftParticles || _softParticleBatchCount != 0,
            selection.VisibleTransmission);
        bool newSnapshot = refract && _hdrSceneTarget.EnsureOpaqueScene(_hdrFormat, _depthFormat);
        _shadowDescriptors.BindOpaqueScene(
            refract ? _hdrSceneTarget.OpaqueColorView : _defaultTextures.BlackView,
            refract ? _hdrSceneTarget.OpaqueDepthView : _defaultTextures.BlackView);
        uniforms.WaveTime = new Vector4(Swell.Seconds, refract ? 2f : Swell != default ? 1f : 0f, _renderExtent.Width, _renderExtent.Height);
        uniforms.RainWeather.W = TerrainReliefMeters;
        uniforms.PreviousWind = _taa.Active && _computePost.SingleSample ? _previousWind : new Vector4(0, 0, 0, -1);
        uniforms.Jitter = new Vector4(_taa.Jitter, SkyIrradianceEnabled ? 1f : 0f, SimplifyDistantTerrain ? 1f : 0f);
        if (atmosphere is { } atmo)
            WriteAtmosphereUniforms(in atmo, in sceneConstants, worldEye, ref rainCloud, ref uniforms);
        _shadowSceneConstants = sceneConstants;
        var activeCascades = UpdateShadowFit(sceneConstants, eye, view.Aspect, view.FocalLength, view.NearPlane, view.FarPlane, ref uniforms, _lightVolumes);
        var localShadowCount = _activeLocalShadowCount;
        var shadowsActive = activeCascades != 0 || localShadowCount != 0;
        WriteSurfaceWetness(ref uniforms);
        WriteWaterRipples();
        WriteLightProbeVolume();
        WriteReflectionHistory(ref uniforms);
        WriteSceneUniforms(in uniforms);
        var casters = SelectFrameShadowCasters(instances, selection.PrimaryShadowCandidateCount, activeCascades, localShadowCount);
        var shadowSelectionTicks = Stopwatch.GetTimestamp() - shadowStart;
        long preparationTicks = 0, uploadTicks = 0;
        var instanceBytes = 0;
        if (packedCount + casters.Packed != 0)
            UploadInstances(instances, instanced ? visibleInstances : default, packedCount,
                instanced, activeCascades, localShadowCount, casters.Packed,
                in opacityContext,
                out preparationTicks, out uploadTicks, out instanceBytes);
        var totalSkinnedCasters = casters.Skinned + casters.LocalSkinned;
        var skinning = skinnedVisible + totalSkinnedCasters != 0
            ? UploadSkinnedInstances(skinnedVisible, totalSkinnedCasters, activeCascades, localShadowCount, in opacityContext)
            : default;

        EnsureShadowImages(cascades: activeCascades != 0, localShadows: localShadowCount != 0);
        var clouds = false;
        PrepareVolumetricClouds(frameSlot, eye, worldEye, modelScale, sceneConstants.Projection, ref clouds);
        var fog = false;
        PrepareVolumetricFog(frameSlot, eye, worldEye, modelScale, sceneConstants.Projection, ref fog);

        var recordingStart = Stopwatch.GetTimestamp();
        EnsureSuccess(_vk.ResetCommandBuffer(_commandBuffer, 0), "vkResetCommandBuffer");
        var beginInfo = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        EnsureSuccess(_vk.BeginCommandBuffer(_commandBuffer, &beginInfo), "vkBeginCommandBuffer");
        _shadowMap.RecordPendingLayout(_commandBuffer);
        _localShadowAtlas.RecordPendingLayout(_commandBuffer);
        RecordPendingPostLayouts();
        if (_mipStreaming.Enabled && _mipStreamingOrchestrator is { TrackedCount: > 0 })
            UpdateMipStreaming(worldEye, 2f * MathF.Atan(1f / view.FocalLength));
        _iblResources.RecordPendingSkyCopy(_commandBuffer);
        _bindlessTable.FlushMaterialUploads(_commandBuffer);
        if (recordGpuTiming)
            _gpuTimer.BeginFrame(_vk, _commandBuffer, frameSlot);
        RecordCloudShadow(clouds);
        var hasGrass = IsGrassActive && !_loadingFrame;
        if (hasGrass)
            PrepareAndRecordGrassPlacement(frameSlot, in worldToClip, worldEye);
        if (hasGpuParticles)
            PrepareAndRecordGpuParticleSimulation(frameSlot);
        var shadowDraws = 0;
        LastShadowSubmittedStaticTriangles = 0;
        var shadowFirstInstance = packedCount;
        var shadowSkinnedFirstInstance = skinnedVisible;
        if (activeCascades != 0)
            shadowDraws += RecordShadowPass(_geometry, instances, activeCascades, instanced, instancingEnabled,
                ref shadowFirstInstance, ref shadowSkinnedFirstInstance, casters.Skinned != 0, frameSlot, hasGrass);
        if (localShadowCount != 0)
            shadowDraws += RecordLocalShadowAtlasPass(_geometry, instances, localShadowCount, instanced, instancingEnabled,
                ref shadowFirstInstance, ref shadowSkinnedFirstInstance, casters.LocalSkinned != 0);
        if (recordGpuTiming)
            _gpuTimer.MarkShadowEnd(_vk, _commandBuffer, frameSlot);

        if (useGpuCull)
            _gpuCuller.RecordComputeCulling(_commandBuffer, frameSlot, in worldToClip, _renderExtent);
        if (fog)
            RecordFogVolume();

        var passes = new FramePasses
        {
            FrameSlot = frameSlot,
            InstancingEnabled = instancingEnabled,
            Instanced = instanced,
            DepthPrePass = DepthPrePassEnabled && AreDepthPrePassPipelinesReady,
            Clouds = clouds,
            Fog = fog,
            OpaqueSnapshot = refract,
            NewOpaqueSnapshot = newSnapshot,
            Grass = hasGrass,
            GpuParticles = hasGpuParticles,
            WorldSpaceUI = hasWorldSpaceUI,
            DebugLines = hasDebugLines,
            DebugDepthVertices = debugDepthVerts,
            DebugOverlayVertices = debugOverlayVerts
        };
        _renderGraph.BeginFrame();
        var sceneImages = RegisterSceneImages(in passes);
        if (passes.DepthPrePass)
            RecordDepthPrePass(instances, in view, in selection, in passes, in sceneImages);
        var drawn = RecordScenePass(instances, in view, in selection, in passes, in sceneImages, in uniforms, atmosphere, rainCloud);
        if (recordGpuTiming)
            _gpuTimer.MarkSceneEnd(_vk, _commandBuffer, frameSlot);
        if (useGpuCull || hasGrass)
            _hiZPyramid.RecordBuild(_commandBuffer, _renderExtent);
        RecordPostProcessing(atmosphere, eye, sceneConstants.Projection, modelScale, view.FarPlane, imageIndex, overlayRectangleCount,
            uiQuadCount, view.Yaw, view.Pitch, view.Distance, elapsed, drawn.Draws);
        if (recordGpuTiming)
            _gpuTimer.MarkFrameEnd(_vk, _commandBuffer, frameSlot);
        if (!_loadingFrame && _frameReadback.IsRequested)
            _frameReadback.RecordCopy(_images[imageIndex]);
        EnsureSuccess(_vk.EndCommandBuffer(_commandBuffer), "vkEndCommandBuffer");
        var recordingTicks = Stopwatch.GetTimestamp() - recordingStart;

        var submitTicks = SubmitFrame(imageAvailableSemaphore, _renderFinishedByImage[imageIndex], inFlightFence);
        _previousWind = uniforms.Wind;
        _computePost.Motion.EndFrame();
        _submittedFrameCounter++;
        // The fence of this frame also covers the uploads submitted before it.
        _uploadedSinceLastFrame = false;
        var presentStart = timeFrameWaits ? Stopwatch.GetTimestamp() : 0;
        var presentResult = PresentImage(imageIndex);
        var presentTicks = timeFrameWaits ? Stopwatch.GetTimestamp() - presentStart : 0;
        if (presentResult == Result.ErrorOutOfDateKhr)
        {
            _frameReadback.CancelPendingSubmission();
            _swapchainNeedsRecreation = true;
            _frameIndex = (frameSlot + 1) % MaxFramesInFlight;
            return;
        }
        if (presentResult != Result.SuboptimalKhr)
            EnsureSuccess(presentResult, "vkQueuePresentKHR");
        _swapchainNeedsRecreation = presentResult == Result.SuboptimalKhr || acquireResult == Result.SuboptimalKhr;
        LastPresentedMesh = _uploadedMesh;
        LastPresentedMeshBatchCount = drawn.Batches;
        LastPresentedVisibility = new VulkanViewportVisibility(selection.Candidates, selection.Candidates - selection.TotalVisible, drawn.Draws, selectionTicks)
        {
            SubmittedTriangles = drawn.Triangles
        };
        LastPresentedSubmission = new VulkanViewportSubmission(preparationTicks, uploadTicks, recordingTicks, submitTicks, instanceBytes)
        {
            FenceWaitTicks = fenceWaitTicks,
            ImageAcquireTicks = acquireTicks,
            QueuePresentTicks = presentTicks
        };
        LastPresentedSkinning = skinning;
        LastPresentedShadows = new VulkanShadowSubmission(shadowsActive, casters.Primary + SumCasters() + totalSkinnedCasters, shadowDraws,
            casters.Packed * sizeof(GpuInstance), shadowSelectionTicks)
        {
            CascadeCount = activeCascades,
            RenderedCascadeMask = shadowsActive ? _activeShadowDirtyMask : 0u,
            SubmittedStaticTriangles = LastShadowSubmittedStaticTriangles
        };
        // Loading-screen frames are not counted, so frame numbers (captures, profiles, smoke runs) start with the first game frame.
        if (!_loadingFrame)
        {
            _presentedFrameCount++;
            _frameReadback.CompleteSubmission(frameSlot, _presentedFrameCount, _extent, _surfaceFormat);
        }
        if (recordGpuTiming)
            _gpuTimer.RecordSubmittedPresent(frameSlot, _presentedFrameCount);
        _frameIndex = (frameSlot + 1) % MaxFramesInFlight;
    }

    private long SubmitFrame(Semaphore imageAvailable, Semaphore renderFinished, Fence inFlightFence)
    {
        // Wait for swapchain acquisition only at color attachment output so shadow/compute/scene work overlaps with presentation.
        var waitStages = PipelineStageFlags.ColorAttachmentOutputBit;
        var commandBuffer = _commandBuffer;
        var submitInfo = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &imageAvailable,
            PWaitDstStageMask = &waitStages,
            CommandBufferCount = 1,
            PCommandBuffers = &commandBuffer,
            SignalSemaphoreCount = 1,
            PSignalSemaphores = &renderFinished
        };
        EnsureSuccess(_vk!.ResetFences(_device, 1, &inFlightFence), "vkResetFences");
        var submitStart = Stopwatch.GetTimestamp();
        EnsureSuccess(_vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, inFlightFence), "vkQueueSubmit");
        return Stopwatch.GetTimestamp() - submitStart;
    }

    private Result PresentImage(uint imageIndex)
    {
        var renderFinished = _renderFinishedByImage[imageIndex];
        var swapchain = _swapchain;
        var presentInfo = new PresentInfoKHR
        {
            SType = StructureType.PresentInfoKhr,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &renderFinished,
            SwapchainCount = 1,
            PSwapchains = &swapchain,
            PImageIndices = &imageIndex
        };
        return _swapchainApi!.QueuePresent(_presentQueue, &presentInfo);
    }

    private int SumCasters()
    {
        var total = 0;
        foreach (var batch in _meshBatches.Values)
            total += batch.CasterCount + batch.LocalCasterCount;
        return total;
    }


    private void WriteBindlessIndirectCommandMap(
        int frameSlot,
        int cmdStart,
        ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials,
        MeshResources geometry)
    {
        var slot = 0;
        foreach (ref readonly var primitive in primitives)
        {
            var matIndex = (int)primitive.MaterialIndex;
            if (materials[matIndex].UsesTranslucentPass)
                continue;
            var matSlot = geometry.BindlessMaterialSlots[matIndex];
            _bindlessTable.WriteCommandMaterialIndex(frameSlot, cmdStart + slot, (uint)matSlot);
            slot++;
        }
    }

    internal static bool NeedsOpaqueSceneSnapshot(
        bool swellRefraction,
        bool visibleWater,
        bool hasOpaqueSceneCustomShader,
        bool gpuParticlesNeedOpaqueDepth,
        bool hasSoftParticles,
        bool visibleTransmission) =>
        (swellRefraction && visibleWater)
        || hasOpaqueSceneCustomShader
        || gpuParticlesNeedOpaqueDepth
        || hasSoftParticles
        || visibleTransmission;

    internal static OpaqueShader MinimumOpaqueShader(float rain, int rainCells, float wetness, bool ssr, bool lightProbes) =>
        lightProbes || rain > 0f || rainCells > 0 || wetness > 0f ? OpaqueShader.Full :
        ssr ? OpaqueShader.Lean : OpaqueShader.LeanWithoutSSR;

    /// <summary>
    /// Records the opaque and masked primitives (setting <paramref name="hasTranslucent"/> when it skips a blended one), or with
    /// <paramref name="translucentPass"/> only the blended ones.
    /// </summary>
    private int RecordMeshCommands(MeshResources geometry, ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<int> visibleInstances,
        SceneConstants sceneConstants, bool instanced, int firstInstance, bool translucentPass, bool useDepthEqual,
        ref bool hasTranslucent, ref long submittedTriangles,
        in BoundingBox3 bounds, ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds, MeshDistanceRange? grassCardCullRange,
        in InstanceOpacityContext opacityContext, int gpuCullCmdStart = -1, int gpuCullBatchIndex = -1, int gpuCullCmdCount = 0,
        OpaqueShader minimumShader = OpaqueShader.Full, bool reverseInstances = false)
    {
        var draws = 0;
        var buffersBound = false;
        Pipeline boundPipeline = default;
        var useIndirect = gpuCullCmdStart >= 0 && !translucentPass && instanced;
        var indirectSlot = 0;
        VkBuffer* vertexBuffers = stackalloc VkBuffer[2] { geometry.ActiveVertexBuffer, useIndirect ? _gpuCuller.CurrentCulledInstanceBuffer : _instanceBuffer.Handle };
        ulong* offsets = stackalloc ulong[2] { 0, 0 };
        var pushStages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit;
        var currentCull = (CullModeFlags)(-1);

        var targetColorPipeline = translucentPass
            ? (instanced ? _pipelines.SceneInstancedBlend : _pipelines.SceneBlend)
            : useDepthEqual
                ? (instanced ? _pipelines.SceneInstancedDepthEqual : _pipelines.SceneDepthEqual)
                : (instanced ? _pipelines.SceneInstancedOpaque : _pipelines.SceneOpaque);

        if (!translucentPass && minimumShader != OpaqueShader.Full && geometry.OpaqueShader >= minimumShader)
        {
            var useSimplePoints = instanced && _localLightsAllSimplePoints;
            var simple = useDepthEqual
                ? (useSimplePoints && _sceneInstancedSimplePointDepthEqual.Handle != 0
                    ? _sceneInstancedSimplePointDepthEqual
                    : instanced ? _pipelines.SceneInstancedSimpleDepthEqual : _pipelines.SceneSimpleDepthEqual)
                : (useSimplePoints && _sceneInstancedSimplePointOpaque.Handle != 0
                    ? _sceneInstancedSimplePointOpaque
                    : instanced ? _pipelines.SceneInstancedSimpleOpaque : _pipelines.SceneSimpleOpaque);
            if (simple.Handle != 0)
                targetColorPipeline = simple;
        }

        if (useIndirect && gpuCullBatchIndex >= 0 && gpuCullCmdCount > 0 &&
            _bindlessTable.IsReady && geometry.AllOpaqueBindlessReady && targetColorPipeline.Handle != 0)
        {
            foreach (ref readonly var primitive in primitives)
            {
                if (materials[(int)primitive.MaterialIndex].UsesTranslucentPass)
                    hasTranslucent = true;
                else
                    submittedTriangles += (long)(primitive.IndexCount / 3) * visibleInstances.Length;
            }
            _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, targetColorPipeline);
            _vk.CmdBindVertexBuffers(_commandBuffer, 0, 2u, vertexBuffers, offsets);
            _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
            _vk.CmdSetCullMode(_commandBuffer, geometry.OpaqueCullMode);
            var defaultMaterialSet = geometry.MaterialDescriptors[0];
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &defaultMaterialSet, 0, null);
            sceneConstants.BaseColor = Vector4.One;
            sceneConstants.UseVertexNormals = geometry.OpaqueHasVertexNormals ? 1f : 0f;
            sceneConstants.ShadowCascade = VulkanBindlessMaterialTable.EncodeColorDrawBaseCommand(
                _frameIndex * VulkanBindlessMaterialTable.MaxIndirectDrawMappingsPerFrame + gpuCullCmdStart);
            _vk.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
            _gpuCuller.RecordIndirectDrawCount(
                _commandBuffer, gpuCullBatchIndex, gpuCullCmdStart, (uint)gpuCullCmdCount,
                _drawIndirectCountEnabled, _multiDrawIndirectEnabled);
            return 1;
        }

        foreach (var primitive in primitives)
        {
            var material = materials[(int)primitive.MaterialIndex];
            var isBlend = material.UsesTranslucentPass;
            if (isBlend != translucentPass)
            {
                if (isBlend)
                    hasTranslucent = true;
                continue;
            }
            var targetPipeline = targetColorPipeline;
            if (material.CustomShader.IsValid && _customMaterialPipelines is not null)
            {
                var vertexMode = instanced ? PipelineVertexMode.Instanced : PipelineVertexMode.Static;
                var colorMode = translucentPass
                    ? PipelineColorMode.Blend
                    : useDepthEqual && !_customMaterialPipelines.ModifiesVertexPosition(material.CustomShader)
                        ? PipelineColorMode.DepthEqual
                        : PipelineColorMode.Opaque;
                if (_customMaterialPipelines.TryGetOrCreatePipeline(
                    _vk!, _device, _pipelineCache, material.CustomShader, vertexMode, colorMode,
                    _hdrFormat, _depthFormat, _pipelineLayout, _msaaSamples, 0, _shaderOverrideDirectory,
                    out var customPipeline))
                {
                    targetPipeline = customPipeline;
                }
            }
            if (targetPipeline.Handle == 0)
            {
                targetPipeline = instanced ? _prelimInstancedPipeline : _prelimPipeline;
                _asyncPipelineCompiler.RecordFallbackDraw();
            }
            if (targetPipeline.Handle != boundPipeline.Handle)
            {
                _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, targetPipeline);
                boundPipeline = targetPipeline;
            }
            if (!buffersBound)
            {
                _vk!.CmdBindVertexBuffers(_commandBuffer, 0, instanced ? 2u : 1u, vertexBuffers, offsets);
                _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
                buffersBound = true;
            }
            submittedTriangles += (long)(primitive.IndexCount / 3) * visibleInstances.Length;
            SetMaterialCullMode(in material, ref currentCull);
            sceneConstants.Metallic = material.Metallic;
            sceneConstants.Roughness = material.Roughness;
            sceneConstants.UseVertexNormals = primitive.HasVertexNormals ? 1f : 0f;
            var descriptor = geometry.MaterialDescriptors[(int)primitive.MaterialIndex];
            _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &descriptor, 0, null);
            draws += RecordPrimitiveInstances(
                in primitive, instances, visibleInstances, ref sceneConstants, instanced, firstInstance,
                useIndirect, gpuCullCmdStart, ref indirectSlot, in bounds, transformedBounds,
                grassCardCullRange, in opacityContext, pushStages, reverseInstances);
        }
        return draws;
    }

    private void RecordMeshDepthCommands(MeshResources geometry, ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<int> visibleInstances,
        SceneConstants sceneConstants, bool instanced, int firstInstance, bool hasPartialOpacity,
        in BoundingBox3 bounds, ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds, MeshDistanceRange? grassCardCullRange,
        in InstanceOpacityContext opacityContext, int gpuCullCmdStart = -1, int gpuCullBatchIndex = -1, int gpuCullCmdCount = 0)
    {
        var buffersBound = false;
        Pipeline boundPipeline = default;
        var useIndirect = gpuCullCmdStart >= 0 && instanced;
        var indirectSlot = 0;
        VkBuffer* vertexBuffers = stackalloc VkBuffer[2] { geometry.ActiveVertexBuffer, useIndirect ? _gpuCuller.CurrentCulledInstanceBuffer : _instanceBuffer.Handle };
        ulong* offsets = stackalloc ulong[2] { 0, 0 };
        var pushStages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit;
        var currentCull = (CullModeFlags)(-1);

        if (useIndirect && gpuCullBatchIndex >= 0 && gpuCullCmdCount > 0 && !hasPartialOpacity)
        {
            var canConsolidateDepth = true;
            var hasDepthOpaque = false;
            CullModeFlags agreedDepthCull = default;
            foreach (ref readonly var primitive in primitives)
            {
                var mat = materials[(int)primitive.MaterialIndex];
                if (mat.UsesTranslucentPass)
                    continue;
                if (mat.AlphaMode == MaterialAlphaMode.Mask ||
                    (mat.CustomShader.IsValid && _customMaterialPipelines?.ModifiesVertexPosition(mat.CustomShader) == true))
                {
                    canConsolidateDepth = false;
                    break;
                }
                var desired = mat.DoubleSided ? CullModeFlags.None : CullModeFlags.BackBit;
                if (!hasDepthOpaque)
                {
                    hasDepthOpaque = true;
                    agreedDepthCull = desired;
                }
                else if (agreedDepthCull != desired)
                {
                    canConsolidateDepth = false;
                    break;
                }
            }
            if (canConsolidateDepth && hasDepthOpaque)
            {
                _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _pipelines.SceneInstancedDepthOnly);
                _vk.CmdBindVertexBuffers(_commandBuffer, 0, 2u, vertexBuffers, offsets);
                _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
                _vk.CmdSetCullMode(_commandBuffer, agreedDepthCull);
                sceneConstants.BaseColor = Vector4.One;
                _vk.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), &sceneConstants);
                _gpuCuller.RecordIndirectDrawCount(
                    _commandBuffer, gpuCullBatchIndex, gpuCullCmdStart, (uint)gpuCullCmdCount,
                    _drawIndirectCountEnabled, _multiDrawIndirectEnabled);
                return;
            }
        }

        foreach (var primitive in primitives)
        {
            var material = materials[(int)primitive.MaterialIndex];
            if (!ShouldDrawDepth(in material, ref indirectSlot))
                continue;
            var needsMask = material.AlphaMode == MaterialAlphaMode.Mask || hasPartialOpacity;
            var targetPipeline = needsMask
                ? (instanced ? _pipelines.SceneInstancedDepthMask : _pipelines.SceneDepthMask)
                : (instanced ? _pipelines.SceneInstancedDepthOnly : _pipelines.SceneDepthOnly);
            if (targetPipeline.Handle != boundPipeline.Handle)
            {
                _vk!.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, targetPipeline);
                boundPipeline = targetPipeline;
            }
            if (!buffersBound)
            {
                _vk!.CmdBindVertexBuffers(_commandBuffer, 0, instanced ? 2u : 1u, vertexBuffers, offsets);
                _vk.CmdBindIndexBuffer(_commandBuffer, geometry.Indices.Handle, 0, IndexType.Uint32);
                buffersBound = true;
            }
            SetMaterialCullMode(in material, ref currentCull);
            sceneConstants.Metallic = material.Metallic;
            sceneConstants.Roughness = material.Roughness;
            sceneConstants.UseVertexNormals = primitive.HasVertexNormals ? 1f : 0f;
            if (needsMask)
            {
                var descriptor = geometry.MaterialDescriptors[(int)primitive.MaterialIndex];
                _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &descriptor, 0, null);
            }
            _ = RecordPrimitiveInstances(
                in primitive, instances, visibleInstances, ref sceneConstants, instanced, firstInstance,
                useIndirect, gpuCullCmdStart, ref indirectSlot, in bounds, transformedBounds,
                grassCardCullRange, in opacityContext, pushStages);
        }
    }

    internal bool ShouldDrawDepth(in MeshMaterial material, ref int indirectSlot)
    {
        if (material.UsesTranslucentPass)
            return false;
        if (!material.CustomShader.IsValid || _customMaterialPipelines?.ModifiesVertexPosition(material.CustomShader) != true)
            return true;

        // EnqueueBatch reserves a command for every non-blended primitive, even when only the color pass draws it.
        indirectSlot++;
        return false;
    }

    private void SetMaterialCullMode(in MeshMaterial material, ref CullModeFlags currentCull)
    {
        var desiredCull = (material.DoubleSided || material.AlphaMode != MaterialAlphaMode.Opaque)
            ? CullModeFlags.None
            : CullModeFlags.BackBit;
        if (desiredCull != currentCull)
        {
            _vk!.CmdSetCullMode(_commandBuffer, desiredCull);
            currentCull = desiredCull;
        }
    }

    private int RecordPrimitiveInstances(
        in MeshPrimitive primitive,
        ReadOnlySpan<ViewportMeshInstance> instances,
        ReadOnlySpan<int> visibleInstances,
        ref SceneConstants sceneConstants,
        bool instanced,
        int firstInstance,
        bool useIndirect,
        int gpuCullCmdStart,
        ref int indirectSlot,
        in BoundingBox3 bounds,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds,
        MeshDistanceRange? grassCardCullRange,
        in InstanceOpacityContext opacityContext,
        ShaderStageFlags pushStages,
        bool reverseInstances = false)
    {
        if (instanced)
        {
            sceneConstants.BaseColor = Vector4.One;
            fixed (SceneConstants* constantsPtr = &sceneConstants)
                _vk!.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), constantsPtr);
            if (useIndirect)
            {
                _gpuCuller.RecordIndirectDraw(_commandBuffer, gpuCullCmdStart + indirectSlot++);
                return 1;
            }
            if (reverseInstances && visibleInstances.Length > 1)
            {
                for (var k = visibleInstances.Length - 1; k >= 0; k--)
                    _vk!.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, 1u, primitive.FirstIndex, 0, (uint)(firstInstance + k));
                return visibleInstances.Length;
            }
            _vk!.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)visibleInstances.Length, primitive.FirstIndex, 0, (uint)firstInstance);
            return 1;
        }

        var draws = 0;
        var opacityActive = opacityContext.IsActive;
        var hasTransformedBounds = !transformedBounds.IsEmpty;
        for (var step = 0; step < visibleInstances.Length; step++)
        {
            var index = visibleInstances[reverseInstances ? visibleInstances.Length - 1 - step : step];
            ref readonly var instance = ref instances[index];
            var orientation = instance.Orientation;
            var effectiveOpacity = opacityActive
                ? ComputeEffectiveOpacity(
                    in instance,
                    in bounds,
                    hasTransformedBounds ? transformedBounds[index] : default,
                    hasTransformedBounds,
                    grassCardCullRange,
                    in opacityContext)
                : instance.Opacity;
            sceneConstants.BaseColor = new Vector4(instance.Tint, 1f + (instance.SurfaceStains >> 24));
            sceneConstants.InstancePosition = instance.Position;
            sceneConstants.InstanceOrientation = new Vector4(orientation.X, orientation.Y, orientation.Z, orientation.W);
            sceneConstants.InstanceScale = new Vector4(instance.Scale, effectiveOpacity);
            fixed (SceneConstants* constantsPtr = &sceneConstants)
                _vk!.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), constantsPtr);
            _vk!.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, 1, primitive.FirstIndex, 0, 0);
            draws++;
        }
        return draws;
    }
}
