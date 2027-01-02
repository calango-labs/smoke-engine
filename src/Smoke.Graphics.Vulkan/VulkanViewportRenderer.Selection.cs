using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>The camera of one frame. <see cref="Eye"/> is relative to the model center, and <see cref="WorldEye"/> is in world space.</summary>
    private struct FrameView
    {
        public SceneConstants Scene;
        public Vector3 Eye;
        public Vector3 WorldEye;
        public Vector3 Up;
        public float Yaw;
        public float Pitch;
        public float Distance;
        public float Aspect;
        public float FocalLength;
        public float NearPlane;
        public float FarPlane;
        public Matrix4x4 WorldToClip;
        public bool HasGeometry;
        public bool UseGpuCull;
    }

    /// <summary>What the color pass draws. The selected indices stay in the renderer's reused buffers.</summary>
    private struct FrameSelection
    {
        public int Candidates;
        public int VisibleCount;
        public int SkinnedVisible;
        public int TotalVisible;
        public int PackedCount;
        public int PrimaryShadowCandidateCount;
        public bool VisibleTransmission;
        public bool VisibleWater;
        public InstanceOpacityContext OpacityContext;
        public int PrimaryGpuCommandStart;
        public int PrimaryGpuBatchIndex;
        public int PrimaryGpuCommandCount;
    }

    private FrameView CreateFrameView(bool needsWorldToClip)
    {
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
        var worldEye = sceneConstants.ModelCenter + eye / sceneConstants.ModelScale;
        var hasGeometry = _meshInstances is not null || _meshBatches.Count != 0 || _skinnedBatches.Count != 0;
        var useGpuCull = GpuDrivenCullingEnabled && GpuInstancingEnabled && !_loadingFrame && hasGeometry;
        var worldToClip = (hasGeometry && (FrustumCullingEnabled || (OcclusionCullingEnabled && _occluderCount > 0) || useGpuCull || IsGrassActive)) || needsWorldToClip
            ? CreateWorldToClip(sceneConstants, eye)
            : default;
        return new FrameView
        {
            Scene = sceneConstants,
            Eye = eye,
            WorldEye = worldEye,
            Up = customCamera?.Up ?? Vector3.UnitY,
            Yaw = yaw,
            Pitch = pitch,
            Distance = distance,
            Aspect = aspect,
            FocalLength = focalLength,
            NearPlane = nearPlane,
            FarPlane = farPlane,
            WorldToClip = worldToClip,
            HasGeometry = hasGeometry,
            UseGpuCull = useGpuCull
        };
    }

    // Absorbs the sway of a camera at rest. An eye that jumps farther in one frame was cut or teleported.
    private const float LevelEyeSlack = 0.05f;
    private const float LevelEyeCut = 1f;

    private Vector3 _levelEye;

    /// <summary>
    /// Moves the point that levels of detail measure from. It trails the camera by a few centimetres, so that a small movement
    /// back and forth across a limit does not alternate the levels. One point for all instances replaces a state in each.
    /// </summary>
    internal static Vector3 FollowLevelEye(Vector3 levelEye, Vector3 eye)
    {
        var offset = levelEye - eye;
        var distance = offset.Length();
        if (distance <= LevelEyeSlack)
            return levelEye;
        return distance < LevelEyeCut ? eye + offset * (LevelEyeSlack / distance) : eye;
    }

    /// <summary>Selects and sorts the visible instances of every batch.</summary>
    private FrameSelection SelectFrameInstances(ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view)
    {
        var instancingEnabled = GpuInstancingEnabled;
        ViewFrustum? frustum = FrustumCullingEnabled && view.HasGeometry ? new ViewFrustum(view.WorldToClip) : null;
        var occlusionBuffer = view.HasGeometry ? BuildOcclusionBuffer(in view.WorldToClip) : null;
        var collectShadowCandidates = ShadowsEnabled;
        var opacityContext = new InstanceOpacityContext(
            view.WorldEye, view.FocalLength, _renderExtent.Height, _screenSizeCulling, _universalDitherFadeMeters,
            _levelEye = FollowLevelEye(_levelEye, view.WorldEye));
        var visibleCount = SelectVisibleInstances(instances, in _meshBounds,
            _meshInstances is null || view.UseGpuCull ? null : frustum,
            view.WorldEye, _visibleInstances, collectShadowCandidates ? _primaryShadowCandidates : default,
            out var candidates, out var primaryShadowCandidateCount, _primaryInstanceBounds,
            simdBounds: _meshInstances is null ? null : _primarySimdBounds,
            occlusionBuffer: _meshInstances is null || view.UseGpuCull ? null : occlusionBuffer, worldToClip: view.WorldToClip,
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
                view.WorldEye,
                sortFrontToBack,
                out _,
                out _primaryHasPartialOpacity,
                opacityContext: _meshInstances is null ? default : opacityContext,
                sortDescending: _primaryIsPureTranslucent);
        }
        else
        {
            _primaryHasPartialOpacity = false;
        }
        var instanced = instancingEnabled && _meshInstances is not null;
        var packedCount = instanced ? visibleCount : 0;
        var totalVisible = visibleCount;
        if (_orderedBatches.Length < _meshBatches.Count)
        {
            _orderedBatches = new MeshBatch[_meshBatches.Count];
            _orderedBatchDistances = new float[_meshBatches.Count];
        }
        var visibleTransmission = visibleCount > 0 && _geometry?.HasTransmissiveMaterials == true;
        var visibleWater = visibleCount > 0 && _geometry?.HasWaterMaterials == true;
        _orderedBatchCount = 0;
        foreach (var batch in _meshBatches.Values)
        {
            batch.GpuCullCommandIndex = -1;
            batch.GpuCullBatchIndex = -1;
            batch.GpuCullCommandCount = 0;
            if (batch.SimdBounds is null && batch.Instances.Length >= Vector<float>.Count)
                batch.SimdBounds = new BatchSimdBounds(batch.TransformedBounds);
            var batchCullRange = CullUnexpandedGrassCards ? batch.GrassCardCullRange : null;
            var reuse = batch.SelectionReuse;
            var inputs = new SelectionInputs(view.WorldToClip, view.WorldEye, frustum.HasValue && !view.UseGpuCull,
                collectShadowCandidates, sortFrontToBack, batchCullRange, opacityContext);
            // Occluders can move without changing the other inputs.
            if (reuse.TryReuse(in inputs, canReuse: occlusionBuffer is null))
            {
                _reusedBatchSelections++;
            }
            else
            {
                batch.VisibleCount = SelectVisibleInstances(batch.Instances, in batch.Bounds, view.UseGpuCull ? null : frustum, view.WorldEye,
                    batch.Selection, collectShadowCandidates ? batch.ShadowCandidates : default,
                    out reuse.Candidates, out batch.ShadowCandidateCount, batch.TransformedBounds, batch.SimdBounds,
                    batchCullRange, view.UseGpuCull ? null : occlusionBuffer, view.WorldToClip, opacityContext);
                SortSelectionAndAnalyze(
                    batch.Instances,
                    in batch.Bounds,
                    batch.TransformedBounds,
                    batch.Selection.AsSpan(0, batch.VisibleCount),
                    batch.SortDistances,
                    view.WorldEye,
                    sortFrontToBack,
                    out reuse.NearestDistanceSquared,
                    out batch.HasPartialOpacity,
                    batchCullRange,
                    opacityContext,
                    sortDescending: batch.IsPureTranslucent);
            }
            candidates += reuse.Candidates;
            totalVisible += batch.VisibleCount;
            if (batch.VisibleCount > 0)
            {
                visibleTransmission |= batch.Geometry?.HasTransmissiveMaterials == true;
                visibleWater |= batch.Geometry?.HasWaterMaterials == true;
                _orderedBatches[_orderedBatchCount] = batch;
                _orderedBatchDistances[_orderedBatchCount] = reuse.NearestDistanceSquared;
                _orderedBatchCount++;
                if (instancingEnabled)
                    packedCount += batch.VisibleCount;
            }
        }
        if (sortFrontToBack && _orderedBatchCount > 1)
            DepthSort.SortAscending(_orderedBatchDistances.AsSpan(0, _orderedBatchCount), _orderedBatches.AsSpan(0, _orderedBatchCount));
        var packedFirst = instanced ? visibleCount : 0;
        for (var i = 0; i < _orderedBatchCount; i++)
        {
            _orderedBatches[i].PackedFirstInstance = packedFirst;
            packedFirst += _orderedBatches[i].VisibleCount;
        }
        var skinnedVisible = SelectSkinnedInstances(frustum, view.WorldEye, collectShadowCandidates, ref candidates, ref visibleTransmission, occlusionBuffer, in view.WorldToClip, in opacityContext);
        totalVisible += skinnedVisible;
        return new FrameSelection
        {
            Candidates = candidates,
            VisibleCount = visibleCount,
            SkinnedVisible = skinnedVisible,
            TotalVisible = totalVisible,
            PackedCount = packedCount,
            PrimaryShadowCandidateCount = primaryShadowCandidateCount,
            VisibleTransmission = visibleTransmission,
            VisibleWater = visibleWater,
            OpacityContext = opacityContext,
            PrimaryGpuCommandStart = -1,
            PrimaryGpuBatchIndex = -1
        };
    }

    /// <summary>Queues the opaque selection for culling on the GPU.</summary>
    private void EnqueueGpuCulling(int frameSlot, ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view, ref FrameSelection selection)
    {
        var instanced = GpuInstancingEnabled && _meshInstances is not null;
        var maxGpuInstances = (instanced && !_primaryHasPartialOpacity ? selection.VisibleCount : 0);
        var maxGpuCommands = (instanced && !_primaryHasPartialOpacity && selection.VisibleCount != 0 ? _meshPrimitives.Length : 0);
        for (var i = 0; i < _orderedBatchCount; i++)
        {
            var batch = _orderedBatches[i];
            if (!batch.HasPartialOpacity && batch.VisibleCount != 0)
            {
                maxGpuInstances += batch.VisibleCount;
                maxGpuCommands += batch.Primitives.Length;
            }
        }
        _gpuCuller.BeginFrame(frameSlot, maxGpuInstances, maxGpuCommands, in view.WorldToClip, _hiZPyramid, _renderExtent, _maxRenderExtent);
        if (instanced && !_primaryHasPartialOpacity && selection.VisibleCount != 0 && _geometry is not null)
        {
            selection.PrimaryGpuCommandStart = _gpuCuller.EnqueueBatch(
                instances, _visibleInstances.AsSpan(0, selection.VisibleCount), _primaryInstanceBounds, in _meshBounds,
                _meshPrimitives.Span, _meshMaterials.Span, out _, out selection.PrimaryGpuBatchIndex, out selection.PrimaryGpuCommandCount);
            if (selection.PrimaryGpuCommandStart >= 0 && _bindlessTable.IsReady && _geometry.AllOpaqueBindlessReady)
                WriteBindlessIndirectCommandMap(frameSlot, selection.PrimaryGpuCommandStart, _meshPrimitives.Span, _meshMaterials.Span, _geometry);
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
}
