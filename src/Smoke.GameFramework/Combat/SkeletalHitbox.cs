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
    private readonly WorldHitVolume[] _worldVolumes;

    public SkeletalHitboxSet(long targetId, ReadOnlySpan<SkeletalHitVolumeDescriptor> descriptors)
    {
        TargetId = targetId;
        _descriptors = new SkeletalHitVolumeDescriptor[descriptors.Length];
        _enabled = new bool[descriptors.Length];
        _worldVolumes = new WorldHitVolume[descriptors.Length];

        for (var i = 0; i < descriptors.Length; i++)
        {
            SkeletalHitVolumeDescriptor.Validate(in descriptors[i]);
            _descriptors[i] = descriptors[i] with { LocalRotation = Quaternion.Normalize(descriptors[i].LocalRotation) };
            _enabled[i] = descriptors[i].Enabled;
        }
    }

    public long TargetId { get; }
    public int VolumeCount => _descriptors.Length;
    public bool HasActiveVolumes { get; private set; }
    public BoundingBox3 AggregateBounds { get; private set; }
    public ReadOnlySpan<SkeletalHitVolumeDescriptor> Descriptors => _descriptors;
    public ReadOnlySpan<WorldHitVolume> WorldVolumes => _worldVolumes;

    /// <summary>Enables or disables a specific volume by <paramref name="volumeId"/>.</summary>
    public bool SetVolumeEnabled(int volumeId, bool enabled)
    {
        var found = false;
        for (var i = 0; i < _descriptors.Length; i++)
        {
            if (_descriptors[i].VolumeId == volumeId)
            {
                _enabled[i] = enabled;
                if (!enabled && _worldVolumes[i].Active)
                    _worldVolumes[i] = _worldVolumes[i] with { Active = false };
                found = true;
            }
        }
        if (found && !enabled)
            RecomputeAggregateBounds();
        return found;
    }

    /// <summary>Enables or disables all volumes belonging to <paramref name="regionId"/>.</summary>
    public int SetRegionEnabled(int regionId, bool enabled)
    {
        var changed = 0;
        for (var i = 0; i < _descriptors.Length; i++)
        {
            if (_descriptors[i].RegionId == regionId)
            {
                _enabled[i] = enabled;
                if (!enabled && _worldVolumes[i].Active)
                    _worldVolumes[i] = _worldVolumes[i] with { Active = false };
                changed++;
            }
        }
        if (changed > 0 && !enabled)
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
    /// Spheres use the maximum absolute axis scale; capsules scale half-segment length along local +Y and
    /// radius by the maximum radial (X/Z) scale; oriented boxes scale each half-extent by its corresponding
    /// axis scale. Joints with non-finite or degenerate (near-zero) transforms are marked inactive.
    /// </remarks>
    public void UpdateFromModelTransforms(ReadOnlySpan<Matrix4x4> modelJointTransforms, in Matrix4x4 actorWorldTransform)
    {
        HasActiveVolumes = EvaluateInto(
            TargetId,
            _descriptors,
            _enabled,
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
            modelJointTransforms,
            in actorWorldTransform,
            destination,
            out aggregateBounds);
    }

    private static bool EvaluateInto(
        long targetId,
        ReadOnlySpan<SkeletalHitVolumeDescriptor> descriptors,
        ReadOnlySpan<bool> enabledOverrides,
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

            // Orthonormalize basis to strip shear and handle reflections cleanly.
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
            // Re-orthogonalize uy to guarantee an exact right-handed orthonormal frame.
            uy = Vector3.Normalize(Vector3.Cross(uz, ux));

            var rotMat = new Matrix4x4(
                ux.X, ux.Y, ux.Z, 0f,
                uy.X, uy.Y, uy.Z, 0f,
                uz.X, uz.Y, uz.Z, 0f,
                0f, 0f, 0f, 1f);
            var orientation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));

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

/// <summary>
/// Allocation-free, deterministic geometric queries (raycast, sphere overlap, sphere sweep)
/// against <see cref="SkeletalHitboxSet"/>s and <see cref="WorldHitVolume"/> buffers.
/// </summary>
public static class SkeletalHitQuery
{
    private const float DistanceTieEpsilon = 1e-5f;

    /// <summary>Finds the closest valid hit along a ray against a span of evaluated volumes.</summary>
    public static bool TryRaycast(
        ReadOnlySpan<WorldHitVolume> volumes,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out SkeletalHitResult hit,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        hit = default;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || volumes.IsEmpty)
            return false;

        var hasHit = false;
        var best = default(SkeletalHitResult);
        var limit = maxDistance;

        for (var i = 0; i < volumes.Length; i++)
        {
            ref readonly var vol = ref volumes[i];
            if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                continue;
            if (!RayIntersectsAabbBroadphase(origin, dir, vol.Bounds, limit + DistanceTieEpsilon))
                continue;
            if (!RayIntersectsVolume(origin, dir, limit + DistanceTieEpsilon, in vol, out var t, out var normal))
                continue;
            if (t > maxDistance)
                continue;

            var fraction = maxDistance > 0f ? Math.Clamp(t / maxDistance, 0f, 1f) : 0f;
            var candidate = new SkeletalHitResult(
                vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                t, fraction, origin + dir * t, normal, vol.Priority);

            if (!hasHit || CompareResults(in candidate, in best) < 0)
            {
                best = candidate;
                hasHit = true;
                limit = best.Distance;
            }
        }

        if (!hasHit)
            return false;
        hit = best;
        return true;
    }

    /// <summary>Finds the closest valid hit along a ray across multiple <see cref="SkeletalHitboxSet"/>s using aggregate AABB broadphase.</summary>
    public static bool TryRaycast(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out SkeletalHitResult hit,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        hit = default;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || sets.IsEmpty)
            return false;

        var hasHit = false;
        var best = default(SkeletalHitResult);
        var limit = maxDistance;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!RayIntersectsAabbBroadphase(origin, dir, set.AggregateBounds, limit + DistanceTieEpsilon))
                continue;

            if (TryRaycast(set.WorldVolumes, origin, dir, MathF.Min(maxDistance, limit + DistanceTieEpsilon),
                out var candidate, excludedTargetId, layerMask, requiredRegionId))
            {
                if (candidate.Distance <= maxDistance && (!hasHit || CompareResults(in candidate, in best) < 0))
                {
                    best = candidate;
                    hasHit = true;
                    limit = best.Distance;
                }
            }
        }

        if (!hasHit)
            return false;

        // Recompute fraction against caller's maxDistance since inner limit may have tightened.
        var fraction = maxDistance > 0f ? Math.Clamp(best.Distance / maxDistance, 0f, 1f) : 0f;
        hit = best with { Fraction = fraction };
        return true;
    }

    /// <summary>
    /// Collects all valid hits along a ray into <paramref name="destination"/>, sorted deterministically by
    /// <c>(Distance, -Priority, TargetId, RegionId, VolumeId)</c>.
    /// </summary>
    public static int RaycastAll(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = true,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        truncated = false;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || sets.IsEmpty || destination.IsEmpty)
            return 0;

        var count = 0;
        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!RayIntersectsAabbBroadphase(origin, dir, set.AggregateBounds, maxDistance))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!RayIntersectsAabbBroadphase(origin, dir, vol.Bounds, maxDistance))
                    continue;
                if (!RayIntersectsVolume(origin, dir, maxDistance, in vol, out var t, out var normal))
                    continue;

                var fraction = maxDistance > 0f ? Math.Clamp(t / maxDistance, 0f, 1f) : 0f;
                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    t, fraction, origin + dir * t, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    /// <summary>Finds skeletal volumes overlapping a world-space sphere, sorted deterministically.</summary>
    public static int OverlapSphere(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 center,
        float radius,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = false,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        truncated = false;
        if (!IsFiniteVector(center) || !float.IsFinite(radius) || radius < 0f || sets.IsEmpty || destination.IsEmpty)
            return 0;

        var sphere = new BoundingSphere(center, radius);
        var count = 0;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!sphere.Intersects(set.AggregateBounds))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!sphere.Intersects(vol.Bounds))
                    continue;
                if (!SphereOverlapsVolume(center, radius, in vol, out var dist, out var contactPos, out var normal))
                    continue;

                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    dist, 0f, contactPos, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    /// <summary>
    /// Sweeps a sphere of <paramref name="radius"/> continuously from <paramref name="start"/> to <paramref name="end"/>
    /// against skeletal hit volumes, writing contacts sorted deterministically into <paramref name="destination"/>.
    /// </summary>
    public static int SweepSphere(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 start,
        Vector3 end,
        float radius,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = true,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        truncated = false;
        if (!IsFiniteVector(start) || !IsFiniteVector(end) || !float.IsFinite(radius) || radius < 0f ||
            sets.IsEmpty || destination.IsEmpty)
            return 0;

        var delta = end - start;
        var length = delta.Length();
        if (length <= 1e-6f)
        {
            return OverlapSphere(sets, start, radius, destination, out truncated,
                deduplicateByTarget, excludedTargetId, layerMask, requiredRegionId);
        }

        var dir = delta / length;
        var pad = new Vector3(radius);
        var sweepBounds = new BoundingBox3(Vector3.Min(start, end) - pad, Vector3.Max(start, end) + pad);
        var count = 0;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!sweepBounds.Intersects(set.AggregateBounds))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!sweepBounds.Intersects(vol.Bounds))
                    continue;
                if (!SweepSphereAgainstVolume(start, dir, length, radius, in vol, out var t, out var contactPos, out var normal))
                    continue;

                var fraction = Math.Clamp(t / length, 0f, 1f);
                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    t, fraction, contactPos, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    private static void InsertResult(
        in SkeletalHitResult candidate,
        Span<SkeletalHitResult> destination,
        ref int count,
        ref bool truncated,
        bool deduplicateByTarget)
    {
        if (deduplicateByTarget)
        {
            for (var k = 0; k < count; k++)
            {
                if (destination[k].TargetId == candidate.TargetId)
                {
                    if (CompareResults(in candidate, in destination[k]) < 0)
                    {
                        destination[k] = candidate;
                        SortResults(destination[..count]);
                    }
                    return;
                }
            }
        }

        if (count < destination.Length)
        {
            destination[count++] = candidate;
            SortResults(destination[..count]);
        }
        else
        {
            truncated = true;
            var last = count - 1;
            if (CompareResults(in candidate, in destination[last]) < 0)
            {
                destination[last] = candidate;
                SortResults(destination[..count]);
            }
        }
    }

    internal static int CompareResults(in SkeletalHitResult a, in SkeletalHitResult b)
    {
        var diff = a.Distance - b.Distance;
        if (MathF.Abs(diff) > DistanceTieEpsilon)
            return diff < 0f ? -1 : 1;

        var prioCmp = b.Priority.CompareTo(a.Priority);
        if (prioCmp != 0)
            return prioCmp;

        var targetCmp = a.TargetId.CompareTo(b.TargetId);
        if (targetCmp != 0)
            return targetCmp;

        var regionCmp = a.RegionId.CompareTo(b.RegionId);
        if (regionCmp != 0)
            return regionCmp;

        return a.VolumeId.CompareTo(b.VolumeId);
    }

    private static void SortResults(Span<SkeletalHitResult> span)
    {
        for (var i = 1; i < span.Length; i++)
        {
            var key = span[i];
            var j = i - 1;
            while (j >= 0 && CompareResults(in key, in span[j]) < 0)
            {
                span[j + 1] = span[j];
                j--;
            }
            span[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesFilter(in WorldHitVolume vol, long excludedTargetId, uint layerMask, int? requiredRegionId)
    {
        if (!vol.Active)
            return false;
        if (excludedTargetId != 0 && vol.TargetId == excludedTargetId)
            return false;
        if ((vol.LayerMask & layerMask) == 0u)
            return false;
        if (requiredRegionId.HasValue && vol.RegionId != requiredRegionId.Value)
            return false;
        return true;
    }

    private static bool ValidateRay(Vector3 origin, Vector3 direction, float maxDistance, out Vector3 unitDir)
    {
        unitDir = default;
        if (!IsFiniteVector(origin) || !IsFiniteVector(direction) ||
            !float.IsFinite(maxDistance) || maxDistance < 0f)
            return false;
        var lenSq = direction.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f)
            return false;
        unitDir = direction / MathF.Sqrt(lenSq);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool RayIntersectsAabbBroadphase(Vector3 origin, Vector3 dir, BoundingBox3 bounds, float maxDist)
    {
        var tMin = 0f;
        var tMax = maxDist;
        if (!SlabRange(origin.X, dir.X, bounds.Min.X, bounds.Max.X, ref tMin, ref tMax)) return false;
        if (!SlabRange(origin.Y, dir.Y, bounds.Min.Y, bounds.Max.Y, ref tMin, ref tMax)) return false;
        if (!SlabRange(origin.Z, dir.Z, bounds.Min.Z, bounds.Max.Z, ref tMin, ref tMax)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlabRange(float o, float d, float min, float max, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(d) < 1e-8f)
            return o >= min - 1e-6f && o <= max + 1e-6f;
        var inv = 1f / d;
        var t1 = (min - o) * inv;
        var t2 = (max - o) * inv;
        if (t1 > t2) (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax + 1e-6f;
    }

    private static bool RayIntersectsVolume(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 normal)
    {
        return vol.Shape switch
        {
            HitVolumeShapeKind.Sphere => RayIntersectsSphere(origin, dir, maxDist, vol.Center, vol.Dimensions.X, out distance, out normal),
            HitVolumeShapeKind.Capsule => RayIntersectsCapsule(origin, dir, maxDist, vol.Center, vol.Orientation, vol.Dimensions.X, vol.Dimensions.Y, out distance, out normal),
            _ => RayIntersectsOrientedBox(origin, dir, maxDist, vol.Center, vol.Orientation, vol.Dimensions, out distance, out normal)
        };
    }

    private static bool RayIntersectsSphere(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        float radius,
        out float distance,
        out Vector3 normal)
    {
        var oc = origin - center;
        var rSq = radius * radius;
        var c = Vector3.Dot(oc, oc) - rSq;
        if (c <= 0f)
        {
            distance = 0f;
            normal = -dir;
            return true;
        }

        var b = Vector3.Dot(oc, dir);
        if (b > 0f)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        var disc = b * b - c;
        if (disc < -1e-6f)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        var t = -b - MathF.Sqrt(MathF.Max(0f, disc));
        if (t < 0f) t = 0f;
        if (t > maxDist)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        distance = t;
        var hitPoint = origin + dir * t;
        var n = hitPoint - center;
        var nLenSq = n.LengthSquared();
        normal = nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : -dir;
        return true;
    }

    private static bool RayIntersectsCapsule(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        Quaternion orientation,
        float radius,
        float halfLen,
        out float distance,
        out Vector3 normal)
    {
        if (halfLen <= 1e-6f)
            return RayIntersectsSphere(origin, dir, maxDist, center, radius, out distance, out normal);

        var invQ = Quaternion.Conjugate(orientation);
        var lo = Vector3.Transform(origin - center, invQ);
        var ld = Vector3.Transform(dir, invQ);

        // Check origin inside capsule.
        var clampedY = Math.Clamp(lo.Y, -halfLen, halfLen);
        var closestAxis = new Vector3(0f, clampedY, 0f);
        if (Vector3.DistanceSquared(lo, closestAxis) <= radius * radius)
        {
            distance = 0f;
            normal = -dir;
            return true;
        }

        var bestT = float.PositiveInfinity;
        var bestLocalNormal = Vector3.Zero;

        // 1. Infinite cylinder x^2 + z^2 = r^2, clamped to y in [-halfLen, +halfLen].
        var a = ld.X * ld.X + ld.Z * ld.Z;
        var b = lo.X * ld.X + lo.Z * ld.Z;
        var c = lo.X * lo.X + lo.Z * lo.Z - radius * radius;
        if (a > 1e-12f)
        {
            var disc = b * b - a * c;
            if (disc >= -1e-6f)
            {
                var t = (-b - MathF.Sqrt(MathF.Max(0f, disc))) / a;
                if (t >= 0f && t <= maxDist && t < bestT)
                {
                    var hy = lo.Y + ld.Y * t;
                    if (hy >= -halfLen && hy <= halfLen)
                    {
                        var hx = lo.X + ld.X * t;
                        var hz = lo.Z + ld.Z * t;
                        var n = new Vector3(hx, 0f, hz);
                        var nLen = n.Length();
                        bestT = t;
                        bestLocalNormal = nLen > 1e-6f ? n / nLen : -ld;
                    }
                }
            }
        }

        // 2. Top cap sphere at (0, +halfLen, 0).
        if (RayIntersectsSphere(lo, ld, MathF.Min(maxDist, bestT), new Vector3(0f, halfLen, 0f), radius, out var tTop, out var nTop) &&
            tTop < bestT)
        {
            bestT = tTop;
            bestLocalNormal = nTop;
        }

        // 3. Bottom cap sphere at (0, -halfLen, 0).
        if (RayIntersectsSphere(lo, ld, MathF.Min(maxDist, bestT), new Vector3(0f, -halfLen, 0f), radius, out var tBot, out var nBot) &&
            tBot < bestT)
        {
            bestT = tBot;
            bestLocalNormal = nBot;
        }

        if (!float.IsFinite(bestT))
        {
            distance = 0f;
            normal = default;
            return false;
        }

        distance = bestT;
        normal = Vector3.Normalize(Vector3.Transform(bestLocalNormal, orientation));
        return true;
    }

    private static bool RayIntersectsOrientedBox(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        Quaternion orientation,
        Vector3 halfExtents,
        out float distance,
        out Vector3 normal)
    {
        var invQ = Quaternion.Conjugate(orientation);
        var lo = Vector3.Transform(origin - center, invQ);
        var ld = Vector3.Transform(dir, invQ);

        if (!RayIntersectsLocalAabb(lo, ld, halfExtents, maxDist, out distance, out var localNormal))
        {
            normal = default;
            return false;
        }

        normal = distance == 0f
            ? -dir
            : Vector3.Normalize(Vector3.Transform(localNormal, orientation));
        return true;
    }

    private static bool RayIntersectsLocalAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 halfExtents,
        float maxDist,
        out float distance,
        out Vector3 localNormal)
    {
        var tMin = float.NegativeInfinity;
        var tMax = float.PositiveInfinity;
        var hitAxis = -1;
        var hitSign = 0f;

        if (!SlabAxis(origin.X, dir.X, -halfExtents.X, halfExtents.X, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Y, dir.Y, -halfExtents.Y, halfExtents.Y, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Z, dir.Z, -halfExtents.Z, halfExtents.Z, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign))
        {
            distance = 0f;
            localNormal = default;
            return false;
        }

        if (tMax < 0f || tMin > maxDist)
        {
            distance = 0f;
            localNormal = default;
            return false;
        }

        if (tMin <= 0f)
        {
            distance = 0f;
            localNormal = -dir;
            return true;
        }

        distance = tMin;
        localNormal = hitAxis switch
        {
            0 => new Vector3(hitSign, 0f, 0f),
            1 => new Vector3(0f, hitSign, 0f),
            2 => new Vector3(0f, 0f, hitSign),
            _ => -dir
        };
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlabAxis(
        float origin, float dir, float min, float max, int axis,
        ref float tMin, ref float tMax, ref int hitAxis, ref float hitSign)
    {
        if (MathF.Abs(dir) < 1e-8f)
            return origin >= min - 1e-6f && origin <= max + 1e-6f;

        var inv = 1f / dir;
        var t1 = (min - origin) * inv;
        var t2 = (max - origin) * inv;
        var sign = -1f;
        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
            sign = 1f;
        }

        if (t1 > tMin)
        {
            tMin = t1;
            hitAxis = axis;
            hitSign = sign;
        }
        if (t2 < tMax)
            tMax = t2;

        return tMin <= tMax + 1e-6f;
    }

    private static bool SphereOverlapsVolume(
        Vector3 center,
        float radius,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 contactPos,
        out Vector3 normal)
    {
        switch (vol.Shape)
        {
            case HitVolumeShapeKind.Sphere:
            {
                var diff = center - vol.Center;
                var distSq = diff.LengthSquared();
                var sum = radius + vol.Dimensions.X;
                if (distSq > sum * sum)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                normal = dist > 1e-6f ? diff / dist : Vector3.UnitY;
                distance = MathF.Max(0f, dist - vol.Dimensions.X);
                contactPos = vol.Center + normal * MathF.Min(dist, vol.Dimensions.X);
                return true;
            }
            case HitVolumeShapeKind.Capsule:
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var localCenter = Vector3.Transform(center - vol.Center, invQ);
                var clampedY = Math.Clamp(localCenter.Y, -vol.Dimensions.Y, vol.Dimensions.Y);
                var axisPt = new Vector3(0f, clampedY, 0f);
                var diff = localCenter - axisPt;
                var distSq = diff.LengthSquared();
                var sum = radius + vol.Dimensions.X;
                if (distSq > sum * sum)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                var localNormal = dist > 1e-6f ? diff / dist : Vector3.UnitY;
                var localContact = axisPt + localNormal * MathF.Min(dist, vol.Dimensions.X);
                normal = Vector3.Normalize(Vector3.Transform(localNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(localContact, vol.Orientation);
                distance = MathF.Max(0f, dist - vol.Dimensions.X);
                return true;
            }
            default: // OrientedBox
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var localCenter = Vector3.Transform(center - vol.Center, invQ);
                var clamped = Vector3.Clamp(localCenter, -vol.Dimensions, vol.Dimensions);
                var diff = localCenter - clamped;
                var distSq = diff.LengthSquared();
                if (distSq > radius * radius)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                Vector3 localNormal;
                if (dist > 1e-6f)
                {
                    localNormal = diff / dist;
                }
                else
                {
                    // Center is inside box: push out along nearest face.
                    var dx = vol.Dimensions.X - MathF.Abs(localCenter.X);
                    var dy = vol.Dimensions.Y - MathF.Abs(localCenter.Y);
                    var dz = vol.Dimensions.Z - MathF.Abs(localCenter.Z);
                    if (dx <= dy && dx <= dz)
                        localNormal = new Vector3(localCenter.X >= 0f ? 1f : -1f, 0f, 0f);
                    else if (dy <= dz)
                        localNormal = new Vector3(0f, localCenter.Y >= 0f ? 1f : -1f, 0f);
                    else
                        localNormal = new Vector3(0f, 0f, localCenter.Z >= 0f ? 1f : -1f);
                }
                normal = Vector3.Normalize(Vector3.Transform(localNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(clamped, vol.Orientation);
                distance = dist;
                return true;
            }
        }
    }

    private static bool SweepSphereAgainstVolume(
        Vector3 start,
        Vector3 dir,
        float length,
        float sweepRadius,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 contactPos,
        out Vector3 normal)
    {
        if (sweepRadius <= 1e-6f)
        {
            if (RayIntersectsVolume(start, dir, length, in vol, out distance, out normal))
            {
                contactPos = start + dir * distance;
                return true;
            }
            contactPos = default;
            return false;
        }

        switch (vol.Shape)
        {
            case HitVolumeShapeKind.Sphere:
            {
                if (!RayIntersectsSphere(start, dir, length, vol.Center, vol.Dimensions.X + sweepRadius, out distance, out normal))
                {
                    contactPos = default;
                    return false;
                }
                contactPos = start + dir * distance - normal * sweepRadius;
                return true;
            }
            case HitVolumeShapeKind.Capsule:
            {
                if (!RayIntersectsCapsule(start, dir, length, vol.Center, vol.Orientation,
                    vol.Dimensions.X + sweepRadius, vol.Dimensions.Y, out distance, out normal))
                {
                    contactPos = default;
                    return false;
                }
                contactPos = start + dir * distance - normal * sweepRadius;
                return true;
            }
            default: // OrientedBox: exact ray vs Minkowski-rounded OBB
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var lo = Vector3.Transform(start - vol.Center, invQ);
                var ld = Vector3.Transform(dir, invQ);
                var he = vol.Dimensions;

                // Initial overlap test.
                var initClamped = Vector3.Clamp(lo, -he, he);
                if (Vector3.DistanceSquared(lo, initClamped) <= sweepRadius * sweepRadius)
                {
                    distance = 0f;
                    normal = -dir;
                    contactPos = vol.Center + Vector3.Transform(initClamped, vol.Orientation);
                    return true;
                }

                // Broad test against expanded AABB (he + sweepRadius).
                var expanded = he + new Vector3(sweepRadius);
                if (!RayIntersectsLocalAabb(lo, ld, expanded, length, out var tBox, out var boxNormal))
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }

                // Check if expanded-box hit lies on a flat face (at most 1 coordinate outside [-he, he]).
                var hitLocal = lo + ld * tBox;
                var outX = MathF.Abs(hitLocal.X) > he.X + 1e-5f;
                var outY = MathF.Abs(hitLocal.Y) > he.Y + 1e-5f;
                var outZ = MathF.Abs(hitLocal.Z) > he.Z + 1e-5f;
                var outsideAxes = (outX ? 1 : 0) + (outY ? 1 : 0) + (outZ ? 1 : 0);

                if (outsideAxes <= 1)
                {
                    distance = tBox;
                    normal = Vector3.Normalize(Vector3.Transform(boxNormal, vol.Orientation));
                    contactPos = vol.Center + Vector3.Transform(Vector3.Clamp(hitLocal, -he, he), vol.Orientation);
                    return true;
                }

                // Hit entered an edge/corner Voronoi region: test exact rounded edges & corners.
                var bestT = float.PositiveInfinity;
                var bestLocalNormal = Vector3.Zero;
                var bestLocalContact = Vector3.Zero;

                // Test 12 box edges as capsules of radius sweepRadius (which also include all 8 corner spheres!).
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, -he.Y, 0f), Vector3.UnitZ, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, -he.Y, 0f), Vector3.UnitZ, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, he.Y, 0f), Vector3.UnitZ, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, he.Y, 0f), Vector3.UnitZ, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, 0f, -he.Z), Vector3.UnitY, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, 0f, -he.Z), Vector3.UnitY, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, 0f, he.Z), Vector3.UnitY, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, 0f, he.Z), Vector3.UnitY, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, -he.Y, -he.Z), Vector3.UnitX, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, he.Y, -he.Z), Vector3.UnitX, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, -he.Y, he.Z), Vector3.UnitX, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, he.Y, he.Z), Vector3.UnitX, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                if (!float.IsFinite(bestT))
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }

                distance = bestT;
                normal = Vector3.Normalize(Vector3.Transform(bestLocalNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(bestLocalContact, vol.Orientation);
                return true;
            }
        }
    }

    private static void TestEdgeCapsule(
        Vector3 lo, Vector3 ld, float maxDist, float radius,
        Vector3 edgeCenter, Vector3 edgeAxis, float halfLen,
        ref float bestT, ref Vector3 bestNormal, ref Vector3 bestContact)
    {
        // Build a lightweight orientation aligning +Y to edgeAxis.
        var q = edgeAxis == Vector3.UnitY
            ? Quaternion.Identity
            : edgeAxis == Vector3.UnitX
                ? Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI * 0.5f)
                : Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI * 0.5f);

        var limit = MathF.Min(maxDist, bestT);
        if (RayIntersectsCapsule(lo, ld, limit, edgeCenter, q, radius, halfLen, out var t, out var n) && t < bestT)
        {
            bestT = t;
            bestNormal = n;
            bestContact = lo + ld * t - n * radius;
        }
    }
}
