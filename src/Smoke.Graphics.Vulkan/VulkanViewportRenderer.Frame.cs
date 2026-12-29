using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Numerics;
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
        if (_mipStreaming.Enabled && _mipStreamingOrchestrator.TrackedCount > 0)
        {
            var streamEye = _customCamera is { } streamCamera
                ? streamCamera.Eye
                : (_followCamera?.Target ?? _previewCamera.ModelCenter) +
                  Camera3D.ComputeOrbitOffset(
                      _followCamera?.Yaw ?? _previewCamera.Yaw,
                      _followCamera?.Pitch ?? _previewCamera.Pitch,
                      _followCamera?.Distance ?? _previewCamera.Distance) /
                  (_followCamera.HasValue ? 1f : _previewCamera.ModelScale);
            var streamFov = _customCamera is { } fovCamera ? fovCamera.VerticalFovRadians : 2f * MathF.Atan(1f / 1.65f);
            UpdateMipStreaming(streamEye, streamFov);
        }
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
        var customCamera = _customCamera;
        var followCamera = _followCamera;
        var yaw = followCamera?.Yaw ?? _previewCamera.Yaw;
        var pitch = followCamera?.Pitch ?? _previewCamera.Pitch;
        var distance = followCamera?.Distance ?? _previewCamera.Distance;
        var aspect = (float)_extent.Width / _extent.Height;
        float focalLength;
        float nearPlane;
        float farPlane;
        Vector3 eye;
        Vector3 modelCenter;
        float modelScale;
        if (customCamera is { } camera)
        {
            eye = camera.Eye - camera.Target;
            modelCenter = camera.Target;
            modelScale = 1f;
            focalLength = 1f / MathF.Tan(camera.VerticalFovRadians * 0.5f);
            nearPlane = camera.NearPlane;
            farPlane = camera.FarPlane;
            distance = eye.Length();
        }
        else
        {
            eye = Camera3D.ComputeOrbitOffset(yaw, pitch, distance);
            modelCenter = followCamera?.Target ?? _previewCamera.ModelCenter;
            modelScale = followCamera.HasValue ? 1f : _previewCamera.ModelScale;
            focalLength = 1.65f;
            nearPlane = 0.1f;
            farPlane = 100f;
        }
        var sceneConstants = new SceneConstants
        {
            Angle = _sceneTime,
            EyeX = eye.X,
            EyeY = eye.Y,
            EyeZ = eye.Z,
            ModelScale = modelScale,
            ModelCenter = modelCenter,
            InstanceEnabled = _meshInstances is null ? 0f : 1f,
            Projection = new Vector4(focalLength / aspect, focalLength, farPlane / (farPlane - nearPlane),
                -nearPlane * farPlane / (farPlane - nearPlane))
        };
        var selectionStart = Stopwatch.GetTimestamp();
        var worldEye = sceneConstants.ModelCenter + eye / sceneConstants.ModelScale;
        var hasGeometry = _meshInstances is not null || _meshBatches.Count != 0 || _skinnedBatches.Count != 0;
        var instancingEnabled = GpuInstancingEnabled;
        var useGpuCull = GpuDrivenCullingEnabled && instancingEnabled && !_loadingFrame && hasGeometry;
        var hasDebugLines = !_loadingFrame && (debugDepthVerts > 0 || debugOverlayVerts > 0);
        var hasWorldSpaceUI = !_loadingFrame && worldSpaceUIQuadCount > 0;
        var worldToClip = (hasGeometry && (FrustumCullingEnabled || (OcclusionCullingEnabled && _occluderCount > 0) || useGpuCull || IsGrassActive)) || hasDebugLines || hasWorldSpaceUI
            ? CreateWorldToClip(sceneConstants, eye)
            : default;
        ViewFrustum? frustum = FrustumCullingEnabled && hasGeometry ? new ViewFrustum(worldToClip) : null;
        var occlusionBuffer = hasGeometry ? BuildOcclusionBuffer(in worldToClip) : null;
        var collectShadowCandidates = ShadowsEnabled;
        var opacityContext = new InstanceOpacityContext(
            worldEye, focalLength, _renderExtent.Height, _screenSizeCulling, _universalDitherFadeMeters);
        var visibleCount = SelectVisibleInstances(instances, in _meshBounds,
            _meshInstances is null || useGpuCull ? null : frustum,
            worldEye, _visibleInstances, collectShadowCandidates ? _primaryShadowCandidates : default,
            out var candidates, out var primaryShadowCandidateCount, _primaryInstanceBounds,
            simdBounds: _meshInstances is null ? null : _primarySimdBounds,
            occlusionBuffer: _meshInstances is null || useGpuCull ? null : occlusionBuffer, worldToClip: worldToClip,
            opacityContext: _meshInstances is null ? default : opacityContext);
        var sortFrontToBack = FrontToBackSortingEnabled;
        if (visibleCount > 0)
        {
            SortSelectionAndAnalyze(
                instances,
                in _meshBounds,
                _meshInstances is null ? default : _primaryInstanceBounds,
                _visibleInstances.AsSpan(0, visibleCount),
                _primarySortDistances,
                worldEye,
                sortFrontToBack,
                out _,
                out _primaryHasPartialOpacity,
                opacityContext: _meshInstances is null ? default : opacityContext);
        }
        else
        {
            _primaryHasPartialOpacity = false;
        }
        var visibleInstances = _visibleInstances.AsSpan(0, visibleCount);
        var instanced = instancingEnabled && _meshInstances is not null;
        var packedCount = instanced ? visibleCount : 0;
        var totalVisible = visibleCount;
        if (_orderedBatches.Length < _meshBatches.Count)
        {
            _orderedBatches = new MeshBatch[_meshBatches.Count];
            _orderedBatchDistances = new float[_meshBatches.Count];
        }
        _orderedBatchCount = 0;
        foreach (var batch in _meshBatches.Values)
        {
            batch.GpuCullCommandIndex = -1;
            batch.GpuCullBatchIndex = -1;
            batch.GpuCullCommandCount = 0;
            if (batch.SimdBounds is null && batch.Instances.Length >= Vector<float>.Count)
                batch.SimdBounds = new BatchSimdBounds(batch.TransformedBounds);
            var batchCullRange = CullUnexpandedGrassCards ? batch.GrassCardCullRange : null;
            batch.VisibleCount = SelectVisibleInstances(batch.Instances, in batch.Bounds, useGpuCull ? null : frustum, worldEye,
                batch.Selection, collectShadowCandidates ? batch.ShadowCandidates : default,
                out var batchCandidates, out batch.ShadowCandidateCount, batch.TransformedBounds, batch.SimdBounds,
                batchCullRange, useGpuCull ? null : occlusionBuffer, worldToClip, opacityContext);
            candidates += batchCandidates;
            totalVisible += batch.VisibleCount;
            if (batch.VisibleCount > 0)
            {
                SortSelectionAndAnalyze(
                    batch.Instances,
                    in batch.Bounds,
                    batch.TransformedBounds,
                    batch.Selection.AsSpan(0, batch.VisibleCount),
                    batch.SortDistances,
                    worldEye,
                    sortFrontToBack,
                    out var nearestDistSq,
                    out batch.HasPartialOpacity,
                    batchCullRange,
                    opacityContext);
                _orderedBatches[_orderedBatchCount] = batch;
                _orderedBatchDistances[_orderedBatchCount] = nearestDistSq;
                _orderedBatchCount++;
                if (instancingEnabled)
                    packedCount += batch.VisibleCount;
            }
            else
            {
                batch.HasPartialOpacity = false;
            }
        }
        if (sortFrontToBack && _orderedBatchCount > 1)
            DepthSort.SortAscending(_orderedBatchDistances.AsSpan(0, _orderedBatchCount), _orderedBatches.AsSpan(0, _orderedBatchCount));
        var skinnedVisible = SelectSkinnedInstances(frustum, worldEye, collectShadowCandidates, ref candidates, occlusionBuffer, in worldToClip, in opacityContext);
        totalVisible += skinnedVisible;
        var selectionTicks = Stopwatch.GetTimestamp() - selectionStart;

        var primaryGpuCmdStart = -1;
        var primaryGpuBatchIndex = -1;
        var primaryGpuCmdCount = 0;
        if (useGpuCull || IsGrassActive)
            EnsureHiZAndGpuCuller();
        if (skinnedVisible != 0 || _skinnedBatches.Count > 0)
            EnsureSkinnedPipelines();
        if (useGpuCull)
        {
            var maxGpuInstances = (instanced && !_primaryHasPartialOpacity ? visibleCount : 0);
            var maxGpuCommands = (instanced && !_primaryHasPartialOpacity && visibleCount != 0 ? _meshPrimitives.Length : 0);
            for (var i = 0; i < _orderedBatchCount; i++)
            {
                var batch = _orderedBatches[i];
                if (!batch.HasPartialOpacity && batch.VisibleCount != 0)
                {
                    maxGpuInstances += batch.VisibleCount;
                    maxGpuCommands += batch.Primitives.Length;
                }
            }
            _gpuCuller.BeginFrame(frameSlot, maxGpuInstances, maxGpuCommands, in worldToClip, _hiZPyramid, _renderExtent, _maxRenderExtent);
            if (instanced && !_primaryHasPartialOpacity && visibleCount != 0 && _geometry is not null)
            {
                primaryGpuCmdStart = _gpuCuller.EnqueueBatch(
                    instances, visibleInstances, _primaryInstanceBounds, in _meshBounds,
                    _meshPrimitives.Span, _meshMaterials.Span, out _, out primaryGpuBatchIndex, out primaryGpuCmdCount);
                if (primaryGpuCmdStart >= 0 && _bindlessTable.IsReady && _geometry.AllOpaqueBindlessReady)
                    WriteBindlessIndirectCommandMap(frameSlot, primaryGpuCmdStart, _meshPrimitives.Span, _meshMaterials.Span, _geometry);
            }
            for (var i = 0; i < _orderedBatchCount; i++)
            {
                var batch = _orderedBatches[i];
                if (!batch.HasPartialOpacity && batch.VisibleCount != 0 && batch.Geometry is not null)
                {
                    batch.GpuCullCommandIndex = _gpuCuller.EnqueueBatch(
                        batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), batch.TransformedBounds, in batch.Bounds,
                        batch.Primitives.Span, batch.Materials.Span, out _, out batch.GpuCullBatchIndex, out batch.GpuCullCommandCount);
                    if (batch.GpuCullCommandIndex >= 0 && _bindlessTable.IsReady && batch.Geometry.AllOpaqueBindlessReady)
                        WriteBindlessIndirectCommandMap(frameSlot, batch.GpuCullCommandIndex, batch.Primitives.Span, batch.Materials.Span, batch.Geometry);
                }
            }
        }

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
        bool refract = Swell.Refraction
            || (_customMaterialPipelines?.HasOpaqueSceneReader == true)
            || (hasGpuParticles && gpuParticlesNeedOpaqueDepth)
            || _primaryHasSoftParticles || _softParticleBatchCount != 0
            || HasVisibleTransmissiveMaterials(visibleCount, skinnedVisible);
        bool newSnapshot = refract && _hdrSceneTarget.EnsureOpaqueScene(_hdrFormat, _depthFormat);
        _shadowDescriptors.BindOpaqueScene(
            refract ? _hdrSceneTarget.OpaqueColorView : _defaultTextures.BlackView,
            refract ? _hdrSceneTarget.OpaqueDepthView : _defaultTextures.BlackView);
        uniforms.WaveTime = new Vector4(Swell.Seconds, refract ? 2f : Swell != default ? 1f : 0f, _renderExtent.Width, _renderExtent.Height);
        uniforms.RainWeather.W = TerrainReliefMeters;
        uniforms.PreviousWind = _taa.Active && _computePost.SingleSample ? _previousWind : new Vector4(0, 0, 0, -1);
        uniforms.Jitter = new Vector4(_taa.Jitter, SkyIrradianceEnabled ? 1f : 0f, SimplifyDistantTerrain ? 1f : 0f);
        if (atmosphere is { } atmo)
        {
            uniforms.FogColor = new Vector4(atmo.HorizonColor, atmo.SunGlowIntensity);
            // w: 0 without an atmosphere, otherwise 1 plus the aerial haze.
            uniforms.FogDistances = new Vector4(atmo.FogStart, atmo.FogEnd, 1f / sceneConstants.ModelScale, 1f + AerialHaze);
            uniforms.LightColor.W = atmo.ToneMappingEnabled ? atmo.Exposure : 0f;
            var heightFogBaseScene = (atmo.HeightFogBase - sceneConstants.ModelCenter.Y) * sceneConstants.ModelScale;
            uniforms.SkyAmbient = new Vector4(atmo.SkyAmbientColor, atmo.HasHemisphereAmbient ? 1f : 0f);
            uniforms.GroundAmbient = new Vector4(atmo.GroundAmbientColor, heightFogBaseScene);
            uniforms.AtmosphereParams = new Vector4(atmo.HeightFogDensity, atmo.MicroBumpStrength,
                atmo.VignetteIntensity, atmo.DangerPulse);
            uniforms.CloudShadow = new Vector4(Math.Clamp(CloudShadowStrength, 0f, 1f), CloudShadowDrift.X, CloudShadowDrift.Y,
                atmo.CloudCoverage);
            // The sky reads a set cloud shadow map as the sign that the volumetric layer draws the clouds: it then leaves out its
            // painted clouds, and the rain falls from the floor of the layer.
            var rainCellBase = _rainCellCloudBaseAltitude;
            FillCloudShadowUniforms(worldEye, ref uniforms.CloudShadowMap, ref rainCloud, ref rainCellBase);
            if (rainCloud is { IsActive: true } rain)
            {
                uniforms.RainRegion = new Vector4(rain.Center.X, rain.Center.Y, rain.Radii.X, rain.Radii.Y);
                uniforms.RainWeather = new Vector4(rain.Intensity, rain.BaseAltitude, rain.HazeLuminance, TerrainReliefMeters);
            }
            if (_rainCellCount > 0)
            {
                uniforms.RainCellMeta = new Vector4(
                    _rainCellCount,
                    rainCellBase - worldEye.Y,
                    _rainCellHazeLuminance,
                    rainCellBase);
                for (var c = 0; c < _rainCellCount; c++)
                    uniforms.RainCells[c] = _rainCells[c];
            }
            if (SkyIrradianceEnabled && atmo.HasHemisphereAmbient)
            {
                Span<Vector3> sky = stackalloc Vector3[SkyIrradiance.CoefficientCount];
                var skyLight = Light;
                SkyIrradiance.Compute(atmo, in skyLight, sky);
                for (var k = 0; k < SkyIrradiance.CoefficientCount; k++)
                    uniforms.SkySh[k] = new Vector4(sky[k], 0f);
            }
        }
        _shadowSceneConstants = sceneConstants;
        var activeCascades = UpdateShadowFit(sceneConstants, eye, aspect, focalLength, nearPlane, farPlane, ref uniforms, _lightVolumes);
        var localShadowCount = _activeLocalShadowCount;
        var shadowsActive = activeCascades != 0 || localShadowCount != 0;
        WriteSurfaceWetness(ref uniforms);
        WriteWaterRipples();
        WriteLightProbeVolume();
        WriteReflectionHistory(ref uniforms);
        WriteSceneUniforms(in uniforms);
        var primaryCasters = 0;
        var shadowPacked = 0;
        var skinnedCasters = 0;
        var localSkinnedCasters = 0;
        if (shadowsActive)
        {
            var dirtyMask = _activeShadowDirtyMask;
            var primaryCandidates = _primaryShadowCandidates.AsSpan(0, primaryShadowCandidateCount);
            if (activeCascades != 0)
            {
                for (var cascade = 0; cascade < activeCascades; cascade++)
                {
                    if ((dirtyMask & (1u << cascade)) == 0u)
                    {
                        _primaryCasterCounts[cascade] = 0;
                        continue;
                    }
                    var count = SelectShadowCasters(instances, in _meshBounds, _meshInstances is null ? null : _lightVolumes[cascade],
                        primaryCandidates, GetPrimaryCascadeCasters(cascade), _primaryInstanceBounds);
                    _primaryCasterCounts[cascade] = count;
                    primaryCasters += count;
                    if (instanced)
                        shadowPacked += count;
                }
            }
            for (var cascade = activeCascades; cascade < MaxShadowCascades; cascade++)
                _primaryCasterCounts[cascade] = 0;

            if (localShadowCount != 0)
            {
                EnsurePrimaryLocalShadowCasterCapacity(instances.Length);
                for (var slot = 0; slot < localShadowCount; slot++)
                {
                    var count = SelectShadowCasters(instances, in _meshBounds, _meshInstances is null ? null : _localLightVolumes[slot],
                        primaryCandidates, GetPrimaryLocalCascadeCasters(slot), _primaryInstanceBounds);
                    _localShadowCasterCounts[slot] = count;
                    primaryCasters += count;
                    if (instanced)
                        shadowPacked += count;
                }
            }
            for (var slot = localShadowCount; slot < LocalShadowAtlasLayout.MaxShadowLights; slot++)
                _localShadowCasterCounts[slot] = 0;

            var batchCasters = 0;
            foreach (var batch in _meshBatches.Values)
            {
                var batchRadius = (batch.Bounds.Max - batch.Bounds.Min).Length() * 0.5f;
                var batchTotal = 0;
                var casterCandidates = batch.ShadowCandidates.AsSpan(0, batch.ShadowCandidateCount);
                for (var cascade = 0; cascade < activeCascades; cascade++)
                {
                    if ((dirtyMask & (1u << cascade)) == 0u || (cascade > 0 && batchRadius < 0.75f))
                    {
                        batch.CasterCounts[cascade] = 0;
                        continue;
                    }
                    var count = SelectShadowCasters(batch.Instances, in batch.Bounds, _lightVolumes[cascade],
                        casterCandidates, batch.GetCascadeCasters(cascade), batch.TransformedBounds, batch.SimdBounds);
                    batch.CasterCounts[cascade] = count;
                    batchTotal += count;
                }
                for (var cascade = activeCascades; cascade < MaxShadowCascades; cascade++)
                    batch.CasterCounts[cascade] = 0;
                batch.CasterCount = batchTotal;
                batchCasters += batchTotal;

                var batchLocalTotal = 0;
                for (var slot = 0; slot < localShadowCount; slot++)
                {
                    var count = SelectShadowCasters(batch.Instances, in batch.Bounds, _localLightVolumes[slot],
                        casterCandidates, batch.GetLocalCascadeCasters(slot), batch.TransformedBounds, batch.SimdBounds);
                    batch.LocalShadowCasterCounts[slot] = count;
                    batchLocalTotal += count;
                }
                for (var slot = localShadowCount; slot < LocalShadowAtlasLayout.MaxShadowLights; slot++)
                    batch.LocalShadowCasterCounts[slot] = 0;
                batch.LocalCasterCount = batchLocalTotal;
                batchCasters += batchLocalTotal;
            }
            if (instancingEnabled)
                shadowPacked += batchCasters;
            skinnedCasters = activeCascades != 0 ? SelectSkinnedCasters(_lightVolumes.AsSpan(0, activeCascades), dirtyMask) : 0;
            localSkinnedCasters = localShadowCount != 0 ? SelectSkinnedLocalCasters(_localLightVolumes.AsSpan(0, localShadowCount)) : 0;
        }
        else
        {
            _primaryCasterCounts.AsSpan().Clear();
            _localShadowCasterCounts.AsSpan().Clear();
            foreach (var batch in _meshBatches.Values)
            {
                batch.CasterCount = 0;
                batch.CasterCounts.AsSpan().Clear();
                batch.LocalCasterCount = 0;
                batch.LocalShadowCasterCounts.AsSpan().Clear();
            }
            ClearSkinnedCasters();
        }
        var shadowSelectionTicks = Stopwatch.GetTimestamp() - shadowStart;
        long preparationTicks = 0, uploadTicks = 0;
        var instanceBytes = 0;
        if (packedCount + shadowPacked != 0)
            UploadInstances(instances, instanced ? visibleInstances : default, packedCount,
                instanced, activeCascades, localShadowCount, shadowPacked,
                in opacityContext,
                out preparationTicks, out uploadTicks, out instanceBytes);
        var totalSkinnedCasters = skinnedCasters + localSkinnedCasters;
        var skinning = skinnedVisible + totalSkinnedCasters != 0
            ? UploadSkinnedInstances(skinnedVisible, totalSkinnedCasters, activeCascades, localShadowCount, in opacityContext)
            : default;

        var clouds = false;
        PrepareVolumetricClouds(frameSlot, eye, worldEye, modelScale, sceneConstants.Projection, ref clouds);
        var fog = false;
        PrepareVolumetricFog(frameSlot, eye, worldEye, modelScale, sceneConstants.Projection, ref fog);

        if (activeCascades != 0 && _shadowMap.CurrentMapSize < _shadowMapSize)
        {
            _shadowMap.RecreateImage(_shadowMapSize);
            _shadowMap.TransitionForSampling();
            _shadowDescriptors.UpdateShadowMapView(_shadowMap.ArrayView);
        }
        if (localShadowCount != 0 && _localShadowAtlas.CurrentResolution < LocalShadowAtlasLayout.AtlasResolution)
        {
            _localShadowAtlas.Recreate(LocalShadowAtlasLayout.AtlasResolution);
            _localShadowAtlas.TransitionForSampling();
            _shadowDescriptors.UpdateLocalShadowAtlasView(_localShadowAtlas.View);
        }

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

        var recordingStart = Stopwatch.GetTimestamp();
        EnsureSuccess(_vk.ResetCommandBuffer(_commandBuffer, 0), "vkResetCommandBuffer");
        var beginInfo = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        EnsureSuccess(_vk.BeginCommandBuffer(_commandBuffer, &beginInfo), "vkBeginCommandBuffer");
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
                ref shadowFirstInstance, ref shadowSkinnedFirstInstance, skinnedCasters != 0, frameSlot, hasGrass);
        if (localShadowCount != 0)
            shadowDraws += RecordLocalShadowAtlasPass(_geometry, instances, localShadowCount, instanced, instancingEnabled,
                ref shadowFirstInstance, ref shadowSkinnedFirstInstance, localSkinnedCasters != 0);
        if (recordGpuTiming)
            _gpuTimer.MarkShadowEnd(_vk, _commandBuffer, frameSlot);

        if (useGpuCull)
            _gpuCuller.RecordComputeCulling(_commandBuffer, frameSlot, in worldToClip, _renderExtent);
        if (fog)
            RecordFogVolume();

        var viewport = new Viewport(0, 0, _renderExtent.Width, _renderExtent.Height, 0, 1);
        var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = _renderExtent };
        var colorShadowSet = _shadowSet;
        var orderedBatches = _orderedBatches.AsSpan(0, _orderedBatchCount);
        var primarySceneConstants = sceneConstants;
        var useDepthPrePass = DepthPrePassEnabled && AreDepthPrePassPipelinesReady;
        var depthAspect = VulkanDynamicRendering.GetDepthAspect(_depthFormat);
        var depthHasStencil = VulkanDynamicRendering.HasStencil(_depthFormat);
        var msaa = _msaaSamples != SampleCountFlags.Count1Bit;

        _renderGraph.BeginFrame();
        var snapshotColor = RenderGraphImageHandle.Invalid;
        var snapshotDepth = RenderGraphImageHandle.Invalid;
        if (refract)
        {
            var initial = newSnapshot ? RenderGraphImageUsage.Undefined : RenderGraphImageUsage.ShaderRead;
            snapshotColor = _renderGraph.RegisterImage(_hdrSceneTarget.OpaqueColor, ImageAspectFlags.ColorBit, initial);
            snapshotDepth = _renderGraph.RegisterImage(_hdrSceneTarget.OpaqueDepth, depthAspect, initial);
            // The same material pipeline is also bound for opaque draws.
            _renderGraph.DeclareUsage(snapshotColor, RenderGraphImageUsage.ShaderRead);
            _renderGraph.DeclareUsage(snapshotDepth, RenderGraphImageUsage.ShaderRead);
        }
        var depthGraphHandle = _renderGraph.RegisterImage(
            _depthImage, depthAspect, RenderGraphImageUsage.Undefined);
        var hdrGraphHandle = _renderGraph.RegisterImage(
            _hdrSceneTarget.HdrColorImage, ImageAspectFlags.ColorBit, RenderGraphImageUsage.Undefined);
        var msaaColorHandle = msaa
            ? _renderGraph.RegisterImage(_msaaColorTarget.Image, ImageAspectFlags.ColorBit, RenderGraphImageUsage.Undefined)
            : RenderGraphImageHandle.Invalid;
        var resolvedDepthHandle = msaa
            ? _renderGraph.RegisterImage(_hdrSceneTarget.ResolvedDepthImage, depthAspect, RenderGraphImageUsage.Undefined)
            : RenderGraphImageHandle.Invalid;

        if (useDepthPrePass)
        {
            _renderGraph.DeclareUsage(depthGraphHandle, RenderGraphImageUsage.DepthStencilWrite);
            _renderGraph.FlushBarriers(_vk, _commandBuffer);
            VulkanDynamicRendering.BeginDepthRendering(
                _vk, _commandBuffer, _depthImageView, _renderExtent,
                AttachmentLoadOp.Clear, clearDepth: 1f, includeStencil: depthHasStencil);
            _vk.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
            _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &colorShadowSet, 0, null);
            var depthBindlessSet = _bindlessTable.DescriptorSet;
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 3, 1, &depthBindlessSet, 0, null);
            var primaryOpacityContext = _meshInstances is null ? default : opacityContext;
            if (visibleCount != 0)
            {
                RecordMeshDepthCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
                    instances, visibleInstances, primarySceneConstants, instanced, 0, _primaryHasPartialOpacity,
                    in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
                    in primaryOpacityContext, primaryGpuCmdStart, primaryGpuBatchIndex, primaryGpuCmdCount);
            }
            var depthFirstInstance = instanced ? visibleCount : 0;
            sceneConstants.InstanceEnabled = 1f;
            foreach (var batch in orderedBatches)
            {
                RecordMeshDepthCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                    batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), sceneConstants, instancingEnabled,
                    depthFirstInstance, batch.HasPartialOpacity,
                    in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                    in opacityContext, batch.GpuCullCommandIndex, batch.GpuCullBatchIndex, batch.GpuCullCommandCount);
                depthFirstInstance += batch.VisibleCount;
            }
            if (skinnedVisible != 0)
                RecordSkinnedDepthCommands(sceneConstants);
            _vk.CmdEndRendering(_commandBuffer);

            _renderGraph.DeclareUsage(depthGraphHandle, RenderGraphImageUsage.DepthStencilWrite);
        }

        _renderGraph.DeclareUsage(msaa ? msaaColorHandle : hdrGraphHandle, RenderGraphImageUsage.ColorAttachmentWrite);
        if (msaa)
        {
            _renderGraph.DeclareUsage(hdrGraphHandle, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.DeclareUsage(resolvedDepthHandle, RenderGraphImageUsage.DepthStencilWrite);
        }
        if (!useDepthPrePass)
            _renderGraph.DeclareUsage(depthGraphHandle, RenderGraphImageUsage.DepthStencilWrite);
        _renderGraph.FlushBarriers(_vk, _commandBuffer);

        var colorClear = new ClearValue { Color = new ClearColorValue(0.055f, 0.067f, 0.085f, 1f) };
        var depthClear = new ClearValue { DepthStencil = new ClearDepthStencilValue(1f, 0) };
        var colorAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = msaa ? _msaaColorImageView : _hdrColorView,
            ImageLayout = ImageLayout.ColorAttachmentOptimal,
            ResolveMode = msaa ? ResolveModeFlags.AverageBit : ResolveModeFlags.None,
            ResolveImageView = msaa ? _hdrColorView : default,
            ResolveImageLayout = msaa ? ImageLayout.ColorAttachmentOptimal : ImageLayout.Undefined,
            LoadOp = AttachmentLoadOp.Clear,
            StoreOp = msaa ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store,
            ClearValue = colorClear
        };
        var depthAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = _depthImageView,
            ImageLayout = ImageLayout.DepthStencilAttachmentOptimal,
            ResolveMode = msaa ? ResolveModeFlags.SampleZeroBit : ResolveModeFlags.None,
            ResolveImageView = msaa ? _hdrSceneTarget.ResolvedDepthAttachmentView : default,
            ResolveImageLayout = msaa ? ImageLayout.DepthStencilAttachmentOptimal : ImageLayout.Undefined,
            LoadOp = useDepthPrePass ? AttachmentLoadOp.Load : AttachmentLoadOp.Clear,
            StoreOp = msaa ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store,
            ClearValue = depthClear
        };
        var sceneRendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = _renderExtent },
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &colorAttachment,
            PDepthAttachment = &depthAttachment,
            PStencilAttachment = depthHasStencil ? &depthAttachment : null
        };
        if ((clouds || fog || refract) && msaa)
        {
            // Preserve samples across the pass break. Refraction also needs an opaque resolve.
            if (!refract) colorAttachment.ResolveMode = ResolveModeFlags.None;
            colorAttachment.StoreOp = AttachmentStoreOp.Store;
            depthAttachment.StoreOp = AttachmentStoreOp.Store;
        }
        _vk.CmdBeginRendering(_commandBuffer, &sceneRendering);
        _vk.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
        _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &colorShadowSet, 0, null);
        var colorBindlessSet = _bindlessTable.DescriptorSet;
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 3, 1, &colorBindlessSet, 0, null);
        var drawnBatches = visibleCount == 0 ? 0 : 1;
        long submittedTriangles = 0;
        var hasTranslucent = false;
        sceneConstants.InstanceEnabled = 1f;
        var minimumShader = MinimumOpaqueShader(refract, uniforms.RainWeather.X, _rainCellCount,
            uniforms.SurfaceWetness.X, SpecularLightingEnabled && uniforms.SkyAmbient.W > 0.5f && uniforms.ReflectionCenter.W >= 0f);
        var primaryRenderOpacityContext = _meshInstances is null ? default : opacityContext;
        var drawCount = visibleCount == 0 ? 0 : RecordMeshCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
            instances, visibleInstances, primarySceneConstants, instanced, 0, translucentPass: false, useDepthEqual: useDepthPrePass,
            ref hasTranslucent, ref submittedTriangles,
            in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
            in primaryRenderOpacityContext, primaryGpuCmdStart, primaryGpuBatchIndex, primaryGpuCmdCount, minimumShader);
        var firstInstance = instanced ? visibleCount : 0;
        foreach (var batch in orderedBatches)
        {
            drawCount += RecordMeshCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), sceneConstants, instancingEnabled, firstInstance,
                translucentPass: false, useDepthEqual: useDepthPrePass, ref hasTranslucent, ref submittedTriangles,
                in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                in opacityContext, batch.GpuCullCommandIndex, batch.GpuCullBatchIndex, batch.GpuCullCommandCount, minimumShader);
            firstInstance += batch.VisibleCount;
            drawnBatches++;
        }
        var hasSkinnedTranslucent = false;
        if (skinnedVisible != 0)
            drawCount += RecordSkinnedCommands(sceneConstants, translucentPass: false, useDepthEqual: useDepthPrePass,
                ref hasSkinnedTranslucent, ref drawnBatches, ref submittedTriangles);
        if (hasGrass)
            RecordGrassPass(frameSlot, in sceneConstants, ref drawCount);
        if (atmosphere is { } skyAtmo)
        {
            EnsureSkyPipeline();
            _skyPass.Record(in skyAtmo, _light, eye, worldEye, CloudShadowDrift, sceneConstants.Projection, _atmosphereTime, rainCloud);
        }
        if (refract)
        {
            _vk.CmdEndRendering(_commandBuffer);
            var depthSource = msaa ? resolvedDepthHandle : depthGraphHandle;
            _renderGraph.DeclareUsage(hdrGraphHandle, RenderGraphImageUsage.TransferSrc);
            _renderGraph.DeclareUsage(depthSource, RenderGraphImageUsage.TransferSrc);
            _renderGraph.DeclareUsage(snapshotColor, RenderGraphImageUsage.TransferDst);
            _renderGraph.DeclareUsage(snapshotDepth, RenderGraphImageUsage.TransferDst);
            _renderGraph.FlushBarriers(_vk, _commandBuffer);
            CopyOpaqueImage(_hdrSceneTarget.HdrColorImage, _hdrSceneTarget.OpaqueColor, ImageAspectFlags.ColorBit);
            CopyOpaqueImage(msaa ? _hdrSceneTarget.ResolvedDepthImage : _depthImage,
                _hdrSceneTarget.OpaqueDepth, ImageAspectFlags.DepthBit);
            _renderGraph.DeclareUsage(hdrGraphHandle, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.DeclareUsage(depthSource, RenderGraphImageUsage.DepthStencilWrite);
            _renderGraph.DeclareUsage(snapshotColor, RenderGraphImageUsage.ShaderRead);
            _renderGraph.DeclareUsage(snapshotDepth, RenderGraphImageUsage.ShaderRead);
            if (msaa)
            {
                _renderGraph.DeclareUsage(msaaColorHandle, RenderGraphImageUsage.ColorAttachmentWrite);
                _renderGraph.DeclareUsage(depthGraphHandle, RenderGraphImageUsage.DepthStencilWrite);
            }
            _renderGraph.FlushBarriers(_vk, _commandBuffer);
            colorAttachment.LoadOp = depthAttachment.LoadOp = AttachmentLoadOp.Load;
            if (!clouds && !fog) _vk.CmdBeginRendering(_commandBuffer, &sceneRendering);
        }
        if (clouds || fog)
        {
            // Clouds and fog need the opaque depth, and translucent geometry blends over them.
            var colorHandle = msaa ? msaaColorHandle : hdrGraphHandle;
            var readableDepthHandle = msaa ? resolvedDepthHandle : depthGraphHandle;
            if (!refract) _vk.CmdEndRendering(_commandBuffer);
            _renderGraph.DeclareUsage(readableDepthHandle, RenderGraphImageUsage.ShaderRead);
            _renderGraph.DeclareUsage(colorHandle, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.FlushBarriers(_vk, _commandBuffer);
            if (clouds)
                RecordCloudMarch();
            VulkanDynamicRendering.BeginColorRendering(
                _vk, _commandBuffer, colorAttachment.ImageView, _renderExtent, AttachmentLoadOp.Load);
            _vk.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
            _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
            if (clouds)
                RecordCloudComposite();
            if (fog)
                RecordFogComposite();
            _vk.CmdEndRendering(_commandBuffer);

            _renderGraph.DeclareUsage(readableDepthHandle, RenderGraphImageUsage.DepthStencilWrite);
            _renderGraph.DeclareUsage(colorHandle, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.FlushBarriers(_vk, _commandBuffer);
            colorAttachment.LoadOp = AttachmentLoadOp.Load;
            depthAttachment.LoadOp = AttachmentLoadOp.Load;
            if (msaa)
            {
                colorAttachment.ResolveMode = ResolveModeFlags.AverageBit;
                colorAttachment.StoreOp = AttachmentStoreOp.DontCare;
                depthAttachment.StoreOp = AttachmentStoreOp.DontCare;
            }
            _vk.CmdBeginRendering(_commandBuffer, &sceneRendering);
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &colorShadowSet, 0, null);
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 3, 1, &colorBindlessSet, 0, null);
        }
        // Alpha-blended primitives draw last, over opaque geometry and sky, with the same instance ranges.
        if (hasTranslucent)
        {
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &colorShadowSet, 0, null);
            _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 3, 1, &colorBindlessSet, 0, null);
            var unusedTranslucent = false;
            if (visibleCount != 0)
            {
                drawCount += RecordMeshCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
                    instances, visibleInstances, primarySceneConstants, instanced, 0,
                    translucentPass: true, useDepthEqual: false, ref unusedTranslucent, ref submittedTriangles,
                    in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
                    in primaryRenderOpacityContext);
            }
            var blendFirstInstance = instanced ? visibleCount : 0;
            foreach (var batch in orderedBatches)
            {
                if (batch.HasBlendMaterial)
                {
                    drawCount += RecordMeshCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                        batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), sceneConstants, instancingEnabled,
                        blendFirstInstance, translucentPass: true, useDepthEqual: false, ref unusedTranslucent, ref submittedTriangles,
                        in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                        in opacityContext);
                }
                blendFirstInstance += batch.VisibleCount;
            }
        }
        if (hasSkinnedTranslucent && skinnedVisible != 0)
        {
            var unusedSkinnedTranslucent = false;
            drawCount += RecordSkinnedCommands(sceneConstants, translucentPass: true, useDepthEqual: false,
                ref unusedSkinnedTranslucent, ref drawnBatches, ref submittedTriangles);
        }
        if (hasGpuParticles)
            RecordGpuParticlesPass(frameSlot, in sceneConstants, ref drawCount);
        if (hasWorldSpaceUI)
        {
            EnsureWorldSpaceUIPipelines();
            var cameraUp = customCamera is { } activeCamera ? activeCamera.Up : Vector3.UnitY;
            _worldSpaceUIPass!.Record(in worldToClip, worldEye, cameraUp);
        }
        if (hasDebugLines)
        {
            EnsureDebugDrawPipelines();
            _debugDrawPass.Record(worldToClip, debugDepthVerts, debugOverlayVerts);
        }
        _vk.CmdEndRendering(_commandBuffer);
        _renderGraph.DeclareUsage(hdrGraphHandle, RenderGraphImageUsage.ShaderRead);
        _renderGraph.DeclareUsage(msaa ? resolvedDepthHandle : depthGraphHandle, RenderGraphImageUsage.ShaderRead);
        _renderGraph.FlushBarriers(_vk, _commandBuffer);
        if (recordGpuTiming)
            _gpuTimer.MarkSceneEnd(_vk, _commandBuffer, frameSlot);
        if (useGpuCull || hasGrass)
            _hiZPyramid.RecordBuild(_commandBuffer, _renderExtent);
        RecordPostProcessing(atmosphere, eye, sceneConstants.Projection, modelScale, farPlane, imageIndex, overlayRectangleCount,
            uiQuadCount, yaw, pitch, distance, elapsed, drawCount);
        if (recordGpuTiming)
            _gpuTimer.MarkFrameEnd(_vk, _commandBuffer, frameSlot);
        if (!_loadingFrame && _frameReadback.IsRequested)
            _frameReadback.RecordCopy(_images[imageIndex]);
        EnsureSuccess(_vk.EndCommandBuffer(_commandBuffer), "vkEndCommandBuffer");
        var recordingTicks = Stopwatch.GetTimestamp() - recordingStart;

        // Wait for swapchain acquisition only at color attachment output so shadow/compute/scene work overlaps with presentation.
        var waitStages = PipelineStageFlags.ColorAttachmentOutputBit;
        var imageAvailable = imageAvailableSemaphore;
        var commandBuffer = _commandBuffer;
        var renderFinished = _renderFinishedByImage[imageIndex];
        var swapchain = _swapchain;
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
        EnsureSuccess(_vk.ResetFences(_device, 1, &inFlightFence), "vkResetFences");
        var submitStart = Stopwatch.GetTimestamp();
        EnsureSuccess(_vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, inFlightFence), "vkQueueSubmit");
        var submitTicks = Stopwatch.GetTimestamp() - submitStart;
        _previousWind = uniforms.Wind;
        _computePost.Motion.EndFrame();
        _submittedFrameCounter++;
        var presentInfo = new PresentInfoKHR
        {
            SType = StructureType.PresentInfoKhr,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &renderFinished,
            SwapchainCount = 1,
            PSwapchains = &swapchain,
            PImageIndices = &imageIndex
        };
        var presentStart = timeFrameWaits ? Stopwatch.GetTimestamp() : 0;
        var presentResult = _swapchainApi.QueuePresent(_presentQueue, &presentInfo);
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
        LastPresentedMeshBatchCount = drawnBatches;
        LastPresentedVisibility = new VulkanViewportVisibility(candidates, candidates - totalVisible, drawCount, selectionTicks)
        {
            SubmittedTriangles = submittedTriangles
        };
        LastPresentedSubmission = new VulkanViewportSubmission(preparationTicks, uploadTicks, recordingTicks, submitTicks, instanceBytes)
        {
            FenceWaitTicks = fenceWaitTicks,
            ImageAcquireTicks = acquireTicks,
            QueuePresentTicks = presentTicks
        };
        LastPresentedSkinning = skinning;
        LastPresentedShadows = new VulkanShadowSubmission(shadowsActive, primaryCasters + SumCasters() + totalSkinnedCasters, shadowDraws,
            shadowPacked * sizeof(GpuInstance), shadowSelectionTicks)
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

    private bool HasVisibleTransmissiveMaterials(int primaryVisibleCount, int skinnedVisibleCount)
    {
        if (primaryVisibleCount > 0 && _geometry?.HasTransmissiveMaterials == true)
            return true;
        for (var i = 0; i < _orderedBatchCount; i++)
        {
            if (_orderedBatches[i].Geometry?.HasTransmissiveMaterials == true)
                return true;
        }
        if (skinnedVisibleCount > 0)
        {
            foreach (var batch in _skinnedBatches.Values)
            {
                if (batch.VisibleCount > 0 && batch.Geometry?.HasTransmissiveMaterials == true)
                    return true;
            }
        }
        return false;
    }

    internal static OpaqueShader MinimumOpaqueShader(bool refract, float rain, int rainCells, float wetness, bool ssr) =>
        refract || rain > 0f || rainCells > 0 || wetness > 0f ? OpaqueShader.Full :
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
        OpaqueShader minimumShader = OpaqueShader.Full)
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
                grassCardCullRange, in opacityContext, pushStages);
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
        ShaderStageFlags pushStages)
    {
        if (instanced)
        {
            sceneConstants.BaseColor = Vector4.One;
            fixed (SceneConstants* constantsPtr = &sceneConstants)
                _vk!.CmdPushConstants(_commandBuffer, _pipelineLayout, pushStages, 0, (uint)sizeof(SceneConstants), constantsPtr);
            if (useIndirect)
                _gpuCuller.RecordIndirectDraw(_commandBuffer, gpuCullCmdStart + indirectSlot++);
            else
                _vk!.CmdDrawIndexed(_commandBuffer, primitive.IndexCount, (uint)visibleInstances.Length, primitive.FirstIndex, 0, (uint)firstInstance);
            return 1;
        }

        var draws = 0;
        var opacityActive = opacityContext.IsActive;
        var hasTransformedBounds = !transformedBounds.IsEmpty;
        foreach (var index in visibleInstances)
        {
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
