using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Combat;

/// <summary>Analytical primitive shape for a joint-attached query volume.</summary>
public enum HitVolumeShapeKind : byte
{
    Sphere = 0,
    Capsule = 1,
    OrientedBox = 2
}

/// <summary>
/// Immutable descriptor binding a geometric query volume to a pre-resolved skeleton joint index
/// and a consumer-defined opaque region identifier.
/// </summary>
public readonly record struct SkeletalHitVolumeDescriptor(
    int VolumeId,
    int JointIndex,
    int RegionId,
    HitVolumeShapeKind Shape,
    Vector3 LocalOffset,
    Quaternion LocalRotation,
    Vector3 Dimensions,
    uint LayerMask = uint.MaxValue,
    int Priority = 0,
    bool Enabled = true)
{
    /// <summary>Creates a sphere volume attached to <paramref name="jointIndex"/>.</summary>
    public static SkeletalHitVolumeDescriptor Sphere(
        int volumeId,
        int jointIndex,
        int regionId,
        Vector3 localOffset,
        float radius,
        uint layerMask = uint.MaxValue,
        int priority = 0,
        bool enabled = true)
    {
        ValidateCommon(jointIndex, localOffset);
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius), "Sphere radius must be finite and positive.");

        return new SkeletalHitVolumeDescriptor(
            volumeId, jointIndex, regionId, HitVolumeShapeKind.Sphere,
            localOffset, Quaternion.Identity, new Vector3(radius, 0f, 0f),
            layerMask, priority, enabled);
    }

    /// <summary>
    /// Creates a capsule volume aligned along its local +Y axis attached to <paramref name="jointIndex"/>.
    /// Total height is <c>2 * halfSegmentLength + 2 * radius</c>.
    /// </summary>
    public static SkeletalHitVolumeDescriptor Capsule(
        int volumeId,
        int jointIndex,
        int regionId,
        Vector3 localOffset,
        Quaternion localRotation,
        float radius,
        float halfSegmentLength,
        uint layerMask = uint.MaxValue,
        int priority = 0,
        bool enabled = true)
    {
        ValidateCommon(jointIndex, localOffset);
        var normalized = ValidateRotation(localRotation, nameof(localRotation));
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius), "Capsule radius must be finite and positive.");
        if (!float.IsFinite(halfSegmentLength) || halfSegmentLength < 0f)
            throw new ArgumentOutOfRangeException(nameof(halfSegmentLength), "Capsule half-segment length must be finite and non-negative.");

        return new SkeletalHitVolumeDescriptor(
            volumeId, jointIndex, regionId, HitVolumeShapeKind.Capsule,
            localOffset, normalized, new Vector3(radius, halfSegmentLength, 0f),
            layerMask, priority, enabled);
    }

    /// <summary>Creates an oriented box volume attached to <paramref name="jointIndex"/>.</summary>
    public static SkeletalHitVolumeDescriptor OrientedBox(
        int volumeId,
        int jointIndex,
        int regionId,
        Vector3 localOffset,
        Quaternion localRotation,
        Vector3 halfExtents,
        uint layerMask = uint.MaxValue,
        int priority = 0,
        bool enabled = true)
    {
        ValidateCommon(jointIndex, localOffset);
        var normalized = ValidateRotation(localRotation, nameof(localRotation));
        if (!IsFinite(halfExtents) || halfExtents.X <= 0f || halfExtents.Y <= 0f || halfExtents.Z <= 0f)
            throw new ArgumentOutOfRangeException(nameof(halfExtents), "OrientedBox half-extents must be finite and positive.");

        return new SkeletalHitVolumeDescriptor(
            volumeId, jointIndex, regionId, HitVolumeShapeKind.OrientedBox,
            localOffset, normalized, halfExtents,
            layerMask, priority, enabled);
    }

    internal static void Validate(in SkeletalHitVolumeDescriptor descriptor)
    {
        ValidateCommon(descriptor.JointIndex, descriptor.LocalOffset);
        ValidateRotation(descriptor.LocalRotation, nameof(descriptor));
        switch (descriptor.Shape)
        {
            case HitVolumeShapeKind.Sphere:
                if (!float.IsFinite(descriptor.Dimensions.X) || descriptor.Dimensions.X <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(descriptor), "Sphere radius must be finite and positive.");
                break;
            case HitVolumeShapeKind.Capsule:
                if (!float.IsFinite(descriptor.Dimensions.X) || descriptor.Dimensions.X <= 0f ||
                    !float.IsFinite(descriptor.Dimensions.Y) || descriptor.Dimensions.Y < 0f)
                    throw new ArgumentOutOfRangeException(nameof(descriptor), "Capsule requires positive radius and non-negative half-segment length.");
                break;
            case HitVolumeShapeKind.OrientedBox:
                if (!IsFinite(descriptor.Dimensions) ||
                    descriptor.Dimensions.X <= 0f || descriptor.Dimensions.Y <= 0f || descriptor.Dimensions.Z <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(descriptor), "OrientedBox requires finite positive half-extents.");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(descriptor), $"Unsupported shape '{descriptor.Shape}'.");
        }
    }

    private static void ValidateCommon(int jointIndex, Vector3 localOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(jointIndex);
        if (!IsFinite(localOffset))
            throw new ArgumentOutOfRangeException(nameof(localOffset), "Local offset must be finite.");
    }

    private static Quaternion ValidateRotation(Quaternion q, string paramName)
    {
        var lenSq = q.LengthSquared();
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) ||
            !float.IsFinite(lenSq) || lenSq < 1e-12f)
            throw new ArgumentOutOfRangeException(paramName, "Local rotation must be finite and non-zero.");
        return Quaternion.Normalize(q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>Evaluated world-space hitbox volume ready for zero-allocation geometric queries.</summary>
public readonly record struct WorldHitVolume(
    long TargetId,
    int VolumeId,
    int JointIndex,
    int RegionId,
    uint LayerMask,
    int Priority,
    HitVolumeShapeKind Shape,
    bool Active,
    Vector3 Center,
    Quaternion Orientation,
    Vector3 Dimensions,
    BoundingBox3 Bounds);

/// <summary>Geometric contact result from a raycast, overlap, or sweep against skeletal hit volumes.</summary>
public readonly record struct SkeletalHitResult(
    long TargetId,
    int VolumeId,
    int JointIndex,
    int RegionId,
    float Distance,
    float Fraction,
    Vector3 Position,
    Vector3 Normal,
    int Priority);

/// <summary>
/// Opt-in, allocation-free (after construction) collection of skeletal query volumes bound to an arbitrary
/// skeleton's pre-resolved joint indices. Updates explicitly from model-space joint transforms (never skinning
/// palette matrices) and an actor world transform without requiring a renderer, window, GPU, or physics bodies.
/// </summary>
public sealed class SkeletalHitboxSet
{
    private readonly SkeletalHitVolumeDescriptor[] _descriptors;
    private readonly bool[] _enabled;
    private readonly bool[] _evaluatedValid;
    private readonly WorldHitVolume[] _worldVolumes;

    public SkeletalHitboxSet(long targetId, ReadOnlySpan<SkeletalHitVolumeDescriptor> descriptors)
    {
        TargetId = targetId;
        _descriptors = new SkeletalHitVolumeDescriptor[descriptors.Length];
        _enabled = new bool[descriptors.Length];
        _evaluatedValid = new bool[descriptors.Length];
        _worldVolumes = new WorldHitVolume[descriptors.Length];

        for (var i = 0; i < descriptors.Length; i++)
        {
            SkeletalHitVolumeDescriptor.Validate(in descriptors[i]);
            _descriptors[i] = descriptors[i] with { LocalRotation = Quaternion.Normalize(descriptors[i].LocalRotation) };
            _enabled[i] = descriptors[i].Enabled;
        }
    }

    public long TargetId { get; }

    /// <summary>Optional movement proxy to ignore when resolving fallback character hits. Clear to <c>null</c> when the controller is disposed.</summary>
    public Smoke.Physics.CharacterController? MovementProxy { get; set; }

    public int VolumeCount => _descriptors.Length;
    public bool HasActiveVolumes { get; private set; }
    public BoundingBox3 AggregateBounds { get; private set; }
    public ReadOnlySpan<SkeletalHitVolumeDescriptor> Descriptors => _descriptors;
    public ReadOnlySpan<WorldHitVolume> WorldVolumes => _worldVolumes;

    /// <summary>
    /// Enables or disables a specific volume by <paramref name="volumeId"/>.
    /// Re-enabling immediately reactivates the volume only if it was validly evaluated during the most recent
    /// <see cref="UpdateFromModelTransforms"/> call; otherwise it remains inactive until the next pose update.
    /// </summary>
    public bool SetVolumeEnabled(int volumeId, bool enabled)
    {
        var found = false;
        var activeChanged = false;
        for (var i = 0; i < _descriptors.Length; i++)
        {
            if (_descriptors[i].VolumeId == volumeId)
            {
                _enabled[i] = enabled;
                var shouldBeActive = enabled && _evaluatedValid[i];
                if (_worldVolumes[i].Active != shouldBeActive)
                {
                    _worldVolumes[i] = _worldVolumes[i] with { Active = shouldBeActive };
                    activeChanged = true;
                }
                found = true;
            }
        }
        if (activeChanged)
            RecomputeAggregateBounds();
        return found;
    }

    /// <summary>
    /// Enables or disables all volumes belonging to <paramref name="regionId"/>.
    /// Re-enabling immediately reactivates only volumes that were validly evaluated in the most recent pose update.
    /// </summary>
    public int SetRegionEnabled(int regionId, bool enabled)
    {
        var changed = 0;
        var activeChanged = false;
        for (var i = 0; i < _descriptors.Length; i++)
        {
            if (_descriptors[i].RegionId == regionId)
            {
                _enabled[i] = enabled;
                var shouldBeActive = enabled && _evaluatedValid[i];
                if (_worldVolumes[i].Active != shouldBeActive)
                {
                    _worldVolumes[i] = _worldVolumes[i] with { Active = shouldBeActive };
                    activeChanged = true;
                }
                changed++;
            }
        }
        if (activeChanged)
            RecomputeAggregateBounds();
        return changed;
    }

    /// <summary>Returns whether the first volume matching <paramref name="volumeId"/> is currently enabled.</summary>
    public bool IsVolumeEnabled(int volumeId)
    {
        for (var i = 0; i < _descriptors.Length; i++)
        {
            if (_descriptors[i].VolumeId == volumeId)
                return _enabled[i];
        }
        return false;
    }

    /// <summary>
    /// Evaluates all enabled volumes into world space from model-space joint transforms
    /// (e.g. produced by <c>SkeletonPose.ComputeModelTransforms</c>, NOT skinning palette matrices)
    /// composed with <paramref name="actorWorldTransform"/>.
    /// </summary>
    /// <remarks>
    /// Scale contract: uniform and non-uniform scales are extracted along each volume's local basis axes.
    /// Spheres use the maximum absolute axis scale (conservative bound under non-uniform scale); capsules scale
    /// half-segment length along local +Y and radius by the maximum radial (X/Z) scale; oriented boxes scale
    /// each half-extent by its corresponding axis scale. Shear is approximated by orthonormalizing the local basis.
    /// Joints with non-finite, singular, or degenerate (&lt;= 1e-6) transforms are marked inactive.
    /// </remarks>
    public void UpdateFromModelTransforms(ReadOnlySpan<Matrix4x4> modelJointTransforms, in Matrix4x4 actorWorldTransform)
    {
        HasActiveVolumes = EvaluateInto(
            TargetId,
            _descriptors,
            _enabled,
            _evaluatedValid,
            modelJointTransforms,
            in actorWorldTransform,
            _worldVolumes,
            out var bounds);
        AggregateBounds = bounds;
    }

    /// <summary>
    /// Stateless helper that evaluates descriptors into a caller-owned <paramref name="destination"/> buffer
    /// with zero heap allocations.
    /// </summary>
    public static bool EvaluateInto(
        long targetId,
        ReadOnlySpan<SkeletalHitVolumeDescriptor> descriptors,
        ReadOnlySpan<Matrix4x4> modelJointTransforms,
        in Matrix4x4 actorWorldTransform,
        Span<WorldHitVolume> destination,
        out BoundingBox3 aggregateBounds)
    {
        return EvaluateInto(
            targetId,
            descriptors,
            ReadOnlySpan<bool>.Empty,
            Span<bool>.Empty,
            modelJointTransforms,
            in actorWorldTransform,
            destination,
            out aggregateBounds);
    }

    private static bool EvaluateInto(
        long targetId,
        ReadOnlySpan<SkeletalHitVolumeDescriptor> descriptors,
        ReadOnlySpan<bool> enabledOverrides,
        Span<bool> evaluatedValid,
        ReadOnlySpan<Matrix4x4> modelJointTransforms,
        in Matrix4x4 actorWorldTransform,
        Span<WorldHitVolume> destination,
        out BoundingBox3 aggregateBounds)
    {
        if (destination.Length < descriptors.Length)
            throw new ArgumentException($"Destination span requires at least {descriptors.Length} elements.", nameof(destination));

        var hasAny = false;
        var aggMin = Vector3.Zero;
        var aggMax = Vector3.Zero;
        var actorValid = IsFiniteMatrix(in actorWorldTransform);

        for (var i = 0; i < descriptors.Length; i++)
        {
            if (!evaluatedValid.IsEmpty)
                evaluatedValid[i] = false;

            ref readonly var desc = ref descriptors[i];
            var isEnabled = enabledOverrides.IsEmpty ? desc.Enabled : enabledOverrides[i];
            if (!actorValid || !isEnabled || (uint)desc.JointIndex >= (uint)modelJointTransforms.Length)
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            ref readonly var jointModel = ref modelJointTransforms[desc.JointIndex];
            if (!IsFiniteMatrix(in jointModel))
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            // System.Numerics row-vector convention: local -> model -> world.
            var jointWorld = jointModel * actorWorldTransform;
            var center = Vector3.Transform(desc.LocalOffset, jointWorld);
            if (!IsFiniteVector(center))
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            var volWorld = desc.LocalRotation == Quaternion.Identity
                ? jointWorld
                : Matrix4x4.CreateFromQuaternion(desc.LocalRotation) * jointWorld;

            var rx = new Vector3(volWorld.M11, volWorld.M12, volWorld.M13);
            var ry = new Vector3(volWorld.M21, volWorld.M22, volWorld.M23);
            var rz = new Vector3(volWorld.M31, volWorld.M32, volWorld.M33);
            var sx = rx.Length();
            var sy = ry.Length();
            var sz = rz.Length();

            const float minScale = 1e-6f;
            if (!float.IsFinite(sx) || !float.IsFinite(sy) || !float.IsFinite(sz) ||
                sx <= minScale || sy <= minScale || sz <= minScale)
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            // Orthonormalize basis to strip shear and handle reflections cleanly while rejecting singular matrices.
            var ux = rx / sx;
            var uy = ry / sy;
            var uz = Vector3.Cross(ux, uy);
            var uzLen = uz.Length();
            if (!float.IsFinite(uzLen) || uzLen <= minScale)
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }
            uz /= uzLen;
            if (MathF.Abs(Vector3.Dot(uz, rz / sz)) <= minScale)
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }
            // Re-orthogonalize uy to guarantee an exact right-handed orthonormal frame.
            uy = Vector3.Normalize(Vector3.Cross(uz, ux));

            var rotMat = new Matrix4x4(
                ux.X, ux.Y, ux.Z, 0f,
                uy.X, uy.Y, uy.Z, 0f,
                uz.X, uz.Y, uz.Z, 0f,
                0f, 0f, 0f, 1f);
            var orientation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));
            if (!float.IsFinite(orientation.X) || !float.IsFinite(orientation.Y) ||
                !float.IsFinite(orientation.Z) || !float.IsFinite(orientation.W))
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            Vector3 worldDims;
            BoundingBox3 bounds;
            switch (desc.Shape)
            {
                case HitVolumeShapeKind.Sphere:
                {
                    var r = desc.Dimensions.X * MathF.Max(sx, MathF.Max(sy, sz));
                    worldDims = new Vector3(r, 0f, 0f);
                    var ext = new Vector3(r);
                    bounds = new BoundingBox3(center - ext, center + ext);
                    break;
                }
                case HitVolumeShapeKind.Capsule:
                {
                    var r = desc.Dimensions.X * MathF.Max(sx, sz);
                    var halfLen = desc.Dimensions.Y * sy;
                    worldDims = new Vector3(r, halfLen, 0f);
                    var axisOffset = uy * halfLen;
                    var a = center - axisOffset;
                    var b = center + axisOffset;
                    var pad = new Vector3(r);
                    bounds = new BoundingBox3(Vector3.Min(a, b) - pad, Vector3.Max(a, b) + pad);
                    break;
                }
                default: // OrientedBox
                {
                    var he = new Vector3(desc.Dimensions.X * sx, desc.Dimensions.Y * sy, desc.Dimensions.Z * sz);
                    worldDims = he;
                    var worldExt = new Vector3(
                        MathF.Abs(ux.X) * he.X + MathF.Abs(uy.X) * he.Y + MathF.Abs(uz.X) * he.Z,
                        MathF.Abs(ux.Y) * he.X + MathF.Abs(uy.Y) * he.Y + MathF.Abs(uz.Y) * he.Z,
                        MathF.Abs(ux.Z) * he.X + MathF.Abs(uy.Z) * he.Y + MathF.Abs(uz.Z) * he.Z);
                    bounds = new BoundingBox3(center - worldExt, center + worldExt);
                    break;
                }
            }

            if (!IsFiniteVector(worldDims) || !IsFiniteVector(bounds.Min) || !IsFiniteVector(bounds.Max))
            {
                destination[i] = InactiveVolume(targetId, in desc);
                continue;
            }

            if (!evaluatedValid.IsEmpty)
                evaluatedValid[i] = true;

            destination[i] = new WorldHitVolume(
                targetId,
                desc.VolumeId,
                desc.JointIndex,
                desc.RegionId,
                desc.LayerMask,
                desc.Priority,
                desc.Shape,
                Active: true,
                center,
                orientation,
                worldDims,
                bounds);

            if (!hasAny)
            {
                aggMin = bounds.Min;
                aggMax = bounds.Max;
                hasAny = true;
            }
            else
            {
                aggMin = Vector3.Min(aggMin, bounds.Min);
                aggMax = Vector3.Max(aggMax, bounds.Max);
            }
        }

        aggregateBounds = hasAny ? new BoundingBox3(aggMin, aggMax) : default;
        return hasAny;
    }

    private void RecomputeAggregateBounds()
    {
        var hasAny = false;
        var min = Vector3.Zero;
        var max = Vector3.Zero;
        for (var i = 0; i < _worldVolumes.Length; i++)
        {
            if (!_worldVolumes[i].Active)
                continue;
            var b = _worldVolumes[i].Bounds;
            if (!hasAny)
            {
                min = b.Min;
                max = b.Max;
                hasAny = true;
            }
            else
            {
                min = Vector3.Min(min, b.Min);
                max = Vector3.Max(max, b.Max);
            }
        }

        HasActiveVolumes = hasAny;
        AggregateBounds = hasAny ? new BoundingBox3(min, max) : default;
    }

    private static WorldHitVolume InactiveVolume(long targetId, in SkeletalHitVolumeDescriptor desc) =>
        new(targetId, desc.VolumeId, desc.JointIndex, desc.RegionId, desc.LayerMask, desc.Priority,
            desc.Shape, Active: false, Vector3.Zero, Quaternion.Identity, Vector3.Zero, default);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFiniteMatrix(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
