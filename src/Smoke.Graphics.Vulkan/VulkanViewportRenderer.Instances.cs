using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>Visibility work and indexed draws for the scene of a successful present.</summary>
public readonly record struct VulkanViewportVisibility(int Candidates, int Culled, int DrawCalls, long SelectionTicks)
{
    public int VisiblePoses => Candidates - Culled;

    /// <summary>Indexed triangles submitted by the color pass, including every instance.</summary>
    public long SubmittedTriangles { get; init; }
}

public sealed unsafe partial class VulkanViewportRenderer
{
    private static readonly ViewportMeshInstance[] IdentityMeshInstances =
        [new(Vector3.Zero, Quaternion.Identity, Vector3.One)];

    private ViewportMeshInstance[]? _meshInstances;
    private int[] _visibleInstances = new int[1];
    private float[] _primarySortDistances = new float[1];
    private int[] _primaryShadowCandidates = new int[1];
    private ViewFrustum.TransformedBox[] _primaryInstanceBounds = [];
    private BatchSimdBounds? _primarySimdBounds;
    private OccluderBox[] _occluders = [];
    private int _occluderCount;
    private readonly SoftwareOcclusionBuffer _occlusionBuffer = new();
    private bool _primaryHasPartialOpacity;
    private BoundingBox3 _meshBounds;
    private (Vector3 Target, float Yaw, float Pitch, float Distance)? _followCamera;
    private Camera3D? _customCamera;

    /// <summary>Rejects explicitly posed meshes outside the current camera frustum. Enabled by default.</summary>
    public bool FrustumCullingEnabled { get; set; } = true;

    public VulkanViewportVisibility LastPresentedVisibility { get; private set; }

    // Keep this layout in sync with SceneConstants in both viewport shaders (128 bytes maxPushConstantsSize).
    // Angle is the unposed-preview spin; ShadowCascade is the shadow passes' cascade index (the color pass leaves it 0).
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SceneConstants
    {
        public Vector4 BaseColor;
        public float Angle;
        public float EyeX;
        public float EyeY;
        public float EyeZ;
        public float ShadowCascade;
        public float ModelScale;
        public Vector3 ModelCenter;
        public float Metallic;
        public float Roughness;
        public float UseVertexNormals;
        public Vector3 InstancePosition;
        public float InstanceEnabled;
        public Vector4 InstanceOrientation;
        public Vector4 InstanceScale;
        public Vector4 Projection;
    }

    /// <summary>Shows an imported mesh in its authored orientation with the interactive orbit camera.</summary>
    public void SetStaticMeshPreview(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images, ReadOnlyMemory<MeshTexture> textures)
    {
        SetMesh(mesh, images, textures);
        SetMeshInstances(IdentityMeshInstances, _meshBounds.Min, _meshBounds.Max);
        ClearCustomCamera();
    }

    /// <summary>Copies the poses for the current mesh and fits the camera to fixed scene bounds.</summary>
    /// <remarks>Call after selecting a mesh. The next mesh selection resets its poses.</remarks>
    public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (instances.IsEmpty)
            throw new ArgumentException("At least one mesh instance is required.", nameof(instances));
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMax);
        if (boundsMax.X < boundsMin.X || boundsMax.Y < boundsMin.Y || boundsMax.Z < boundsMin.Z)
            throw new ArgumentOutOfRangeException(nameof(boundsMax), "The maximum camera bounds must be finite and at or above the minimum.");

        var poses = new ViewportMeshInstance[instances.Length];
        for (var index = 0; index < poses.Length; index++)
            poses[index] = ValidateInstance(instances[index], nameof(instances));

        FitBounds(boundsMin, boundsMax);
        if (_visibleInstances.Length < poses.Length)
        {
            _visibleInstances = new int[poses.Length];
            _primarySortDistances = new float[poses.Length];
        }
        if (_primaryShadowCandidates.Length < poses.Length)
            _primaryShadowCandidates = new int[poses.Length];
        EnsurePrimaryShadowCasterCapacity(poses.Length);
        if (_primaryInstanceBounds.Length < poses.Length)
            _primaryInstanceBounds = new ViewFrustum.TransformedBox[poses.Length];
        PrepareInstanceBounds(in _meshBounds, poses, _primaryInstanceBounds);
        if (_primarySimdBounds is null)
            _primarySimdBounds = new BatchSimdBounds(_primaryInstanceBounds.AsSpan(0, poses.Length));
        else
            _primarySimdBounds.Refill(_primaryInstanceBounds.AsSpan(0, poses.Length));
        _meshInstances = poses;
        _followCamera = null;
        _shadowCascadeCache.InvalidateAll();
    }

    /// <summary>Sets an instance camera looking at a world-space target with a distance in world units.</summary>
    /// <remarks>Angles are in radians. Selecting a mesh or replacing all its instances restores the preview camera.</remarks>
    public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_meshInstances is null)
            throw new InvalidOperationException("Set mesh instances before setting a follow camera.");
        ArgumentOutOfRangeException.ThrowIfNotFinite(target);
        ArgumentOutOfRangeException.ThrowIfNotFinite(yaw);
        if (!float.IsFinite(pitch) || MathF.Abs(pitch) >= MathF.PI / 2)
            throw new ArgumentOutOfRangeException(nameof(pitch), "The camera pitch must be between -pi/2 and pi/2 radians.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(distance);

        _followCamera = (target, yaw, pitch, distance);
        _customCamera = null;
    }

    /// <summary>Sets an explicit free-look or perspective camera for subsequent frames.</summary>
    public void SetCamera(in Camera3D camera)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfAnyNotFinite([camera.Eye, camera.Target, camera.Up], nameof(camera));
        if (!float.IsFinite(camera.VerticalFovRadians) || camera.VerticalFovRadians <= 0.05f || camera.VerticalFovRadians >= MathF.PI - 0.05f)
            throw new ArgumentOutOfRangeException(nameof(camera), "Camera vertical FOV must lie in (0.05, pi - 0.05).");
        if (!float.IsFinite(camera.NearPlane) || camera.NearPlane <= 0f || !float.IsFinite(camera.FarPlane) || camera.FarPlane <= camera.NearPlane)
            throw new ArgumentOutOfRangeException(nameof(camera), "Camera near/far planes must be positive and ordered.");
        _customCamera = camera;
        _followCamera = null;
    }

    /// <summary>Restores the default preview/orbit camera.</summary>
    public void ClearCustomCamera()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _customCamera = null;
    }

    /// <summary>Updates a single pose while keeping the mesh and camera bounds.</summary>
    public void SetMeshInstance(int index, ViewportMeshInstance instance)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_meshInstances is not { } instances || (uint)index >= (uint)instances.Length)
            throw new ArgumentOutOfRangeException(nameof(index));

        var previous = instances[index];
        SetPreparedInstance(in _meshBounds, ref instances[index], ref _primaryInstanceBounds[index], instance);
        _primarySimdBounds?.Set(index, in _primaryInstanceBounds[index]);
        if (instances[index].Visible)
            _shadowBounds.Include(in _primaryInstanceBounds[index]);
        _computePost.Motion.Track(instances, index, previous);
    }

    private static ViewportMeshInstance ValidateInstance(ViewportMeshInstance instance, string parameterName)
    {
        var orientationLengthSquared = instance.Orientation.LengthSquared();
        if (!IsFinite(instance.Position) ||
            !IsFinite(instance.Scale) || instance.Scale.X <= 0f || instance.Scale.Y <= 0f || instance.Scale.Z <= 0f ||
            !float.IsFinite(orientationLengthSquared) || orientationLengthSquared < 1e-12f)
            throw new ArgumentOutOfRangeException(parameterName, "A mesh pose requires a finite position, positive finite scales and a valid rotation.");

        var tint = instance.Tint;
        if (!IsFinite(tint) || tint.X is < 0f or > 1f || tint.Y is < 0f or > 1f || tint.Z is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(parameterName, "A mesh instance tint requires finite RGB components between zero and one.");
        if (!float.IsFinite(instance.Opacity) || instance.Opacity is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(parameterName, "A mesh instance opacity must be finite and between zero and one.");
        var dent = instance.Dent;
        if (!IsFinite(dent.Center) || !IsFinite(dent.Inward) || !float.IsFinite(dent.Depth) || !float.IsFinite(dent.Radius))
            throw new ArgumentOutOfRangeException(parameterName, "Mesh dent parameters must be finite.");
        if (instance.DeformationLatticeSlot > ISceneRenderQueue.MaxDeformationLatticeSlots)
            throw new ArgumentOutOfRangeException(parameterName, $"Deformation lattice slot must be in [0, {ISceneRenderQueue.MaxDeformationLatticeSlots}].");

        return instance with { SurfaceStains = instance.SurfaceStains & RigidMotionTracker.SurfaceMask, Orientation = Quaternion.Normalize(instance.Orientation) };
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static ViewFrustum.TransformedBox TransformInstanceBounds(in BoundingBox3 bounds, in ViewportMeshInstance instance)
    {
        var transform = new Transform3(instance.Position, instance.Orientation, instance.Scale);
        var dentExpand = instance.Dent.ClampedDepth > 0f ? MeshDent.MaximumDepth : 0f;
        var latticeExpand = instance.DeformationLatticeSlot > 0 ? 0.28f : 0f;
        var maxExpand = MathF.Max(dentExpand, latticeExpand);
        if (maxExpand <= 0f)
            return new(in bounds, transform);
        var expansion = new Vector3(maxExpand);
        var deformed = new BoundingBox3(bounds.Min - expansion, bounds.Max + expansion);
        return new(in deformed, transform);
    }

    private static void PrepareInstanceBounds(
        in BoundingBox3 bounds, ReadOnlySpan<ViewportMeshInstance> instances, Span<ViewFrustum.TransformedBox> prepared)
    {
        for (var i = 0; i < instances.Length; i++)
            prepared[i] = TransformInstanceBounds(in bounds, in instances[i]);
    }

    private void IncludeShadowBounds(ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<ViewFrustum.TransformedBox> prepared)
    {
        for (var i = 0; i < instances.Length; i++)
        {
            if (instances[i].Visible)
                _shadowBounds.Include(in prepared[i]);
        }
    }

    private static void SetPreparedInstance(
        in BoundingBox3 bounds, ref ViewportMeshInstance previous, ref ViewFrustum.TransformedBox prepared,
        ViewportMeshInstance instance)
    {
        instance = ValidateInstance(instance, nameof(instance));
        if (instance.Position != previous.Position || instance.Orientation != previous.Orientation || instance.Scale != previous.Scale ||
            (instance.Dent.ClampedDepth > 0f) != (previous.Dent.ClampedDepth > 0f) ||
            (instance.DeformationLatticeSlot > 0) != (previous.DeformationLatticeSlot > 0))
            prepared = TransformInstanceBounds(in bounds, in instance);
        previous = instance;
    }

    private sealed class BatchSimdBounds
    {
        private float[] _centerX = [];
        private float[] _centerY = [];
        private float[] _centerZ = [];
        private float[] _extentX = [];
        private float[] _extentY = [];
        private float[] _extentZ = [];
        private byte[] _visibleMask = [];
        private int _count;

        public BatchSimdBounds(ReadOnlySpan<ViewFrustum.TransformedBox> boxes) => Refill(boxes);

        public ReadOnlySpan<byte> VisibleMask => _visibleMask.AsSpan(0, _count);

        /// <summary>Takes a new set of boxes, growing the arrays only when the set is larger than any before.</summary>
        public void Refill(ReadOnlySpan<ViewFrustum.TransformedBox> boxes)
        {
            var n = boxes.Length;
            if (n > _centerX.Length)
            {
                _centerX = new float[n];
                _centerY = new float[n];
                _centerZ = new float[n];
                _extentX = new float[n];
                _extentY = new float[n];
                _extentZ = new float[n];
                _visibleMask = new byte[n];
            }
            _count = n;
            for (var i = 0; i < n; i++)
                Set(i, in boxes[i]);
        }

        public void Set(int index, in ViewFrustum.TransformedBox box)
        {
            box.GetAxisAlignedBounds(out var center, out var extent);
            _centerX[index] = center.X;
            _centerY[index] = center.Y;
            _centerZ[index] = center.Z;
            _extentX[index] = extent.X;
            _extentY[index] = extent.Y;
            _extentZ[index] = extent.Z;
        }

        public int Cull(in ViewFrustum frustum) =>
            frustum.IntersectsAxisAlignedBoxes(_centerX.AsSpan(0, _count), _centerY.AsSpan(0, _count), _centerZ.AsSpan(0, _count),
                _extentX.AsSpan(0, _count), _extentY.AsSpan(0, _count), _extentZ.AsSpan(0, _count), _visibleMask.AsSpan(0, _count));
    }

    internal readonly record struct InstanceOpacityContext(
        Vector3 WorldEye,
        float FocalLength,
        float ViewportHeightPixels,
        ScreenSizeCullingPolicy ScreenSizeCulling,
        float UniversalDitherFadeMeters,
        Vector3 LevelEye)
    {
        public float Zoom => FocalLength / MeshDistanceRange.ReferenceFocalLength;

        public Vector3 GetEye(in MeshDistanceRange range) => range.IsLevel ? LevelEye : WorldEye;

        public bool IsActive => ScreenSizeCulling.IsEnabled || UniversalDitherFadeMeters > 0f;
    }

    internal static float ComputeEffectiveOpacity(
        in ViewportMeshInstance instance,
        in BoundingBox3 bounds,
        in ViewFrustum.TransformedBox transformedBound,
        bool hasTransformedBound,
        MeshDistanceRange? grassCardCullRange,
        in InstanceOpacityContext opacityContext)
    {
        var opacity = instance.Opacity;
        if (opacity <= 0f)
            return 0f;

        if (opacityContext.ScreenSizeCulling.IsEnabled)
        {
            Vector3 center;
            float radius;
            if (hasTransformedBound)
            {
                transformedBound.GetAxisAlignedBounds(out center, out var extent);
                radius = extent.Length();
            }
            else
            {
                center = Vector3.Transform(bounds.Center * instance.Scale, instance.Orientation) + instance.Position;
                radius = (bounds.Extents * Vector3.Abs(instance.Scale)).Length();
            }

            var diameter = ScreenSizeVisibility.ComputeProjectedPixelDiameter(
                center, radius, opacityContext.WorldEye, opacityContext.FocalLength, opacityContext.ViewportHeightPixels);
            var screenPolicy = opacityContext.ScreenSizeCulling;
            opacity *= ScreenSizeVisibility.EvaluateOpacityFactor(diameter, in screenPolicy);
            if (opacity <= 0f)
                return 0f;
        }

        if (opacityContext.UniversalDitherFadeMeters > 0f)
        {
            var drawDistance = grassCardCullRange is { } range && !instance.CastsShadow ? range : instance.DrawDistance;
            opacity *= drawDistance.EvaluateFadeFactor(opacityContext.GetEye(in drawDistance), instance.Position, opacityContext.UniversalDitherFadeMeters, opacityContext.Zoom);
        }

        return opacity;
    }

    private static int SelectVisibleInstances(ReadOnlySpan<ViewportMeshInstance> instances,
        in BoundingBox3 bounds, ViewFrustum? frustum, Vector3 eye, Span<int> selection, Span<int> shadowCandidates,
        out int candidates, out int shadowCandidateCount,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds = default,
        BatchSimdBounds? simdBounds = null, MeshDistanceRange? grassCardCullRange = null,
        SoftwareOcclusionBuffer? occlusionBuffer = null, Matrix4x4 worldToClip = default,
        in InstanceOpacityContext opacityContext = default)
    {
        ReadOnlySpan<byte> simdMask = default;
        if (frustum is { } cameraFrustum && simdBounds is not null && instances.Length >= Vector<float>.Count)
        {
            var simdVisible = simdBounds.Cull(in cameraFrustum);
            simdMask = simdBounds.VisibleMask;
            if (simdVisible == 0 && shadowCandidates.IsEmpty)
            {
                candidates = 0;
                for (var i = 0; i < instances.Length; i++)
                {
                    if (instances[i].Visible)
                        candidates++;
                }
                shadowCandidateCount = 0;
                return 0;
            }
        }

        var hasTransformedBounds = !transformedBounds.IsEmpty;
        var opacityActive = opacityContext.IsActive;
        var zoom = opacityContext.Zoom;
        var visible = 0;
        candidates = 0;
        shadowCandidateCount = 0;
        for (var index = 0; index < instances.Length; index++)
        {
            ref readonly var instance = ref instances[index];
            if (!instance.Visible)
                continue;
            candidates++;
            var drawsInColor = instance.Opacity > 0f;
            var castsShadow = !shadowCandidates.IsEmpty && instance.CastsShadow;
            if (!drawsInColor && !castsShadow)
                continue;
            var drawDistance = grassCardCullRange is { } range && !instance.CastsShadow ? range : instance.DrawDistance;
            var rangeEye = drawDistance.IsLevel ? opacityContext.LevelEye : eye;
            var fadeMeters = opacityContext.UniversalDitherFadeMeters;
            // Of the levels that overlap in a fade only one casts the shadow.
            castsShadow = castsShadow && drawDistance.CastsShadow(rangeEye, instance.Position, fadeMeters, zoom);
            // A level that fades in is drawn before its range begins.
            var drawnInRange = drawsInColor && (drawDistance.Contains(rangeEye, instance.Position, zoom) ||
                fadeMeters > 0f && drawDistance.EvaluateFadeFactor(rangeEye, instance.Position, fadeMeters, zoom) > 0f);
            if (!castsShadow && !drawnInRange || instance.DistanceGroup is { } group && !group.Contains(eye))
                continue;
            if (castsShadow)
                shadowCandidates[shadowCandidateCount++] = index;
            if (!drawnInRange)
                continue;
            if (!simdMask.IsEmpty && simdMask[index] == 0)
                continue;
            if (frustum is { } camera &&
                !IntersectsInstance(in camera, in bounds, in instance, transformedBounds, index))
                continue;
            if (occlusionBuffer is not null &&
                !IsInstanceOcclusionVisible(occlusionBuffer, in bounds, in instance, transformedBounds, index, in worldToClip))
                continue;
            if (opacityActive)
            {
                var transformedBound = hasTransformedBounds ? transformedBounds[index] : default;
                if (ComputeEffectiveOpacity(in instance, in bounds, in transformedBound, hasTransformedBounds, grassCardCullRange, in opacityContext) <= 0f)
                    continue;
            }
            selection[visible++] = index;
        }
        return visible;
    }

    private static void SortSelectionAndAnalyze(
        ReadOnlySpan<ViewportMeshInstance> instances,
        in BoundingBox3 bounds,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds,
        Span<int> selection,
        Span<float> distances,
        Vector3 worldEye,
        bool sortFrontToBack,
        out float nearestDistanceSquared,
        out bool hasPartialOpacity,
        MeshDistanceRange? grassCardCullRange = null,
        in InstanceOpacityContext opacityContext = default,
        bool sortDescending = false)
    {
        hasPartialOpacity = false;
        if (selection.IsEmpty)
        {
            nearestDistanceSquared = float.MaxValue;
            return;
        }

        var hasTransformedBounds = !transformedBounds.IsEmpty;
        var opacityActive = opacityContext.IsActive;
        var minDistSq = float.MaxValue;
        for (var i = 0; i < selection.Length; i++)
        {
            var idx = selection[i];
            ref readonly var instance = ref instances[idx];
            var opacity = opacityActive
                ? ComputeEffectiveOpacity(
                    in instance,
                    in bounds,
                    hasTransformedBounds ? transformedBounds[idx] : default,
                    hasTransformedBounds,
                    grassCardCullRange,
                    in opacityContext)
                : instance.Opacity;
            if (opacity < 0.999f)
                hasPartialOpacity = true;

            float distSq;
            if (hasTransformedBounds)
            {
                transformedBounds[idx].GetAxisAlignedBounds(out var center, out var extent);
                var dx = MathF.Max(0f, MathF.Abs(worldEye.X - center.X) - extent.X);
                var dy = MathF.Max(0f, MathF.Abs(worldEye.Y - center.Y) - extent.Y);
                var dz = MathF.Max(0f, MathF.Abs(worldEye.Z - center.Z) - extent.Z);
                distSq = dx * dx + dy * dy + dz * dz;
            }
            else
            {
                distSq = Vector3.DistanceSquared(instance.Position, worldEye);
            }

            distances[i] = distSq;
            if (distSq < minDistSq)
                minDistSq = distSq;
        }

        if (sortFrontToBack && selection.Length > 1)
        {
            if (sortDescending)
                DepthSort.SortDescending(distances.Slice(0, selection.Length), selection);
            else
                DepthSort.SortAscending(distances.Slice(0, selection.Length), selection);
        }

        nearestDistanceSquared = minDistSq;
    }

    private static int SelectShadowCasters(ReadOnlySpan<ViewportMeshInstance> instances, in BoundingBox3 bounds,
        ViewFrustum? lightVolume, ReadOnlySpan<int> candidates, Span<int> selection,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds = default,
        BatchSimdBounds? simdBounds = null)
    {
        if (lightVolume is not { } frustum)
        {
            candidates.CopyTo(selection);
            return candidates.Length;
        }

        ReadOnlySpan<byte> simdMask = default;
        if (simdBounds is not null && candidates.Length >= Vector<float>.Count * 2)
        {
            if (simdBounds.Cull(in frustum) == 0)
                return 0;
            simdMask = simdBounds.VisibleMask;
        }

        var count = 0;
        foreach (var index in candidates)
        {
            if (!simdMask.IsEmpty && simdMask[index] == 0)
                continue;
            if (IntersectsInstance(in frustum, in bounds, in instances[index], transformedBounds, index))
                selection[count++] = index;
        }
        return count;
    }

    /// <summary>Sets solid world-space occluder volumes used when <see cref="OcclusionCullingEnabled"/> is true.</summary>
    public void SetOccluders(ReadOnlySpan<OccluderBox> occluders)
    {
        if (occluders.IsEmpty)
        {
            _occluderCount = 0;
            return;
        }

        if (_occluders.Length < occluders.Length)
            _occluders = new OccluderBox[occluders.Length];

        for (var i = 0; i < occluders.Length; i++)
        {
            ref readonly var box = ref occluders[i];
            _occluders[i] = OccluderBox.CreateValidated(box.Center, box.HalfExtents, box.Rotation);
        }
        _occluderCount = occluders.Length;
    }

    private SoftwareOcclusionBuffer? BuildOcclusionBuffer(in Matrix4x4 worldToClip)
    {
        if (!OcclusionCullingEnabled || _occluderCount == 0)
            return null;

        _occlusionBuffer.Clear();
        for (var i = 0; i < _occluderCount; i++)
            _occlusionBuffer.RasterizeBox(in _occluders[i], in worldToClip);
        _occlusionBuffer.BuildHierarchy();
        return _occlusionBuffer;
    }

    private static bool IsInstanceOcclusionVisible(SoftwareOcclusionBuffer occlusionBuffer, in BoundingBox3 bounds,
        in ViewportMeshInstance instance, ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds, int index,
        in Matrix4x4 worldToClip)
    {
        if (!transformedBounds.IsEmpty)
            return occlusionBuffer.IsBoxVisible(in transformedBounds[index], in worldToClip);

        var transformed = TransformInstanceBounds(in bounds, in instance);
        return occlusionBuffer.IsBoxVisible(in transformed, in worldToClip);
    }

    private static bool IntersectsInstance(in ViewFrustum frustum, in BoundingBox3 bounds, in ViewportMeshInstance instance,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds, int index) =>
        transformedBounds.IsEmpty
            ? frustum.Intersects(TransformInstanceBounds(in bounds, in instance))
            : frustum.Intersects(in transformedBounds[index]);

    private static Matrix4x4 CreateWorldToClip(in SceneConstants scene, Vector3 eye)
    {
        var projection = new Matrix4x4(
            scene.Projection.X, 0f, 0f, 0f,
            0f, -scene.Projection.Y, 0f, 0f,
            0f, 0f, -scene.Projection.Z, -1f,
            0f, 0f, scene.Projection.W, 0f);
        var view = Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitY);
        return Matrix4x4.CreateTranslation(-scene.ModelCenter) *
            Matrix4x4.CreateScale(scene.ModelScale) * view * projection;
    }

    private static ViewFrustum CreateFrustum(in SceneConstants scene, Vector3 eye) =>
        new(CreateWorldToClip(in scene, eye));
}
