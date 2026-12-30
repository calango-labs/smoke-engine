using System.Numerics;

namespace Smoke.Physics;

/// <summary>Collider primitive kind for a body inside an <see cref="ArticulatedRigDefinition"/>.</summary>
public enum ArticulatedBodyShapeKind : byte
{
    Box = 0,
    Capsule = 1,
    Sphere = 2
}

/// <summary>Immutable physical specification of a single rigid body segment in an articulated rig.</summary>
public readonly record struct ArticulatedBodyDescriptor(
    ArticulatedBodyShapeKind ShapeKind,
    Vector3 Dimensions,
    float Mass,
    Vector3 RestLocalPosition,
    Quaternion RestLocalOrientation,
    bool ContinuousCollision = false)
{
    /// <summary>Creates a box body descriptor with full extents <paramref name="size"/> in metres.</summary>
    public static ArticulatedBodyDescriptor Box(
        Vector3 size,
        float mass,
        Vector3 restLocalPosition,
        Quaternion? restLocalOrientation = null,
        bool continuousCollision = false) =>
        new(ArticulatedBodyShapeKind.Box, size, mass, restLocalPosition,
            restLocalOrientation ?? Quaternion.Identity, continuousCollision);

    /// <summary>Creates a capsule body descriptor with <paramref name="radius"/> and <paramref name="cylinderLength"/> in metres.</summary>
    public static ArticulatedBodyDescriptor Capsule(
        float radius,
        float cylinderLength,
        float mass,
        Vector3 restLocalPosition,
        Quaternion? restLocalOrientation = null,
        bool continuousCollision = false) =>
        new(ArticulatedBodyShapeKind.Capsule, new Vector3(radius, cylinderLength, 0f), mass, restLocalPosition,
            restLocalOrientation ?? Quaternion.Identity, continuousCollision);

    /// <summary>Creates a sphere body descriptor with <paramref name="radius"/> in metres.</summary>
    public static ArticulatedBodyDescriptor Sphere(
        float radius,
        float mass,
        Vector3 restLocalPosition,
        Quaternion? restLocalOrientation = null,
        bool continuousCollision = false) =>
        new(ArticulatedBodyShapeKind.Sphere, new Vector3(radius, 0f, 0f), mass, restLocalPosition,
            restLocalOrientation ?? Quaternion.Identity, continuousCollision);
}

/// <summary>Immutable specification of an articulated joint connecting two bodies in an <see cref="ArticulatedRigDefinition"/>.</summary>
public readonly record struct ArticulatedJointDescriptor(
    int ParentBodyIndex,
    int ChildBodyIndex,
    Vector3 LocalOffsetA,
    Vector3 LocalOffsetB,
    Vector3 SwingAxisA,
    Vector3 SwingAxisB,
    float MaxSwingAngleRadians,
    Vector3 TwistAxis,
    Vector3 TwistZeroAxis,
    float MinTwistAngleRadians,
    float MaxTwistAngleRadians,
    bool HasSwingLimit = true,
    bool HasTwistLimit = true,
    JointSpringSettings? LimitSpring = null)
{
    /// <summary>Creates a ball-socket joint with optional symmetric swing and twist limits.</summary>
    public static ArticulatedJointDescriptor BallSocket(
        int parentBodyIndex,
        int childBodyIndex,
        Vector3 localOffsetA,
        Vector3 localOffsetB,
        float maxSwingAngleRadians = 1.2f,
        float minTwistAngleRadians = -0.6f,
        float maxTwistAngleRadians = 0.6f,
        Vector3? swingAxisA = null,
        Vector3? swingAxisB = null,
        Vector3? twistAxis = null,
        Vector3? twistZeroAxis = null,
        bool hasSwingLimit = true,
        bool hasTwistLimit = true,
        JointSpringSettings? limitSpring = null) =>
        new(
            parentBodyIndex,
            childBodyIndex,
            localOffsetA,
            localOffsetB,
            swingAxisA ?? Vector3.UnitY,
            swingAxisB ?? Vector3.UnitY,
            maxSwingAngleRadians,
            twistAxis ?? Vector3.UnitY,
            twistZeroAxis ?? Vector3.UnitZ,
            minTwistAngleRadians,
            maxTwistAngleRadians,
            hasSwingLimit,
            hasTwistLimit,
            limitSpring);
}

/// <summary>
/// Immutable, anatomy-agnostic topology and physical parameters for an articulated rig (humanoid, quadruped,
/// creature, or arbitrary mechanical/organic hierarchy of up to 64 bodies).
/// </summary>
public sealed class ArticulatedRigDefinition
{
    public const int MaximumBodies = 64;

    private readonly ArticulatedBodyDescriptor[] _bodies;
    private readonly ArticulatedJointDescriptor[] _joints;
    private readonly int[] _parentBodies;
    private readonly int[] _parentJoints;
    private readonly int[] _depth;
    private readonly ulong[] _subtreeMasks;
    private readonly Quaternion[] _twistBases;

    public ArticulatedRigDefinition(
        ReadOnlySpan<ArticulatedBodyDescriptor> bodies,
        ReadOnlySpan<ArticulatedJointDescriptor> joints)
    {
        if (bodies.IsEmpty || bodies.Length > MaximumBodies)
            throw new ArgumentOutOfRangeException(nameof(bodies), $"A rig requires between 1 and {MaximumBodies} bodies.");

        var bodyCount = bodies.Length;
        _bodies = new ArticulatedBodyDescriptor[bodyCount];
        for (var i = 0; i < bodyCount; i++)
        {
            var b = bodies[i];
            ValidateBody(in b, i);
            _bodies[i] = b with { RestLocalOrientation = Quaternion.Normalize(b.RestLocalOrientation) };
        }

        _parentBodies = new int[bodyCount];
        _parentJoints = new int[bodyCount];
        Array.Fill(_parentBodies, -1);
        Array.Fill(_parentJoints, -1);

        var jointCount = joints.Length;
        _joints = new ArticulatedJointDescriptor[jointCount];
        _twistBases = new Quaternion[jointCount];

        for (var j = 0; j < jointCount; j++)
        {
            var joint = joints[j];
            ValidateJoint(in joint, bodyCount, j);
            if (_parentBodies[joint.ChildBodyIndex] != -1)
                throw new ArgumentException($"Body {joint.ChildBodyIndex} already has a parent joint.", nameof(joints));

            _parentBodies[joint.ChildBodyIndex] = joint.ParentBodyIndex;
            _parentJoints[joint.ChildBodyIndex] = j;
            _joints[j] = joint;
            _twistBases[j] = joint.HasTwistLimit
                ? CreateTwistBasis(joint.TwistAxis, joint.TwistZeroAxis)
                : Quaternion.Identity;
        }

        // Verify acyclicity and compute depths.
        _depth = new int[bodyCount];
        for (var i = 0; i < bodyCount; i++)
        {
            var steps = 0;
            var cur = _parentBodies[i];
            while (cur >= 0)
            {
                steps++;
                if (steps > bodyCount)
                    throw new ArgumentException($"Joint hierarchy contains a cycle involving body {i}.", nameof(joints));
                cur = _parentBodies[cur];
            }
            _depth[i] = steps;
        }

        // Precompute subtree masks for zero-allocation partial-ragdoll mask queries.
        _subtreeMasks = new ulong[bodyCount];
        for (var i = 0; i < bodyCount; i++)
        {
            var bit = 1ul << i;
            var cur = i;
            while (cur >= 0)
            {
                _subtreeMasks[cur] |= bit;
                cur = _parentBodies[cur];
            }
        }

        AllBodiesMask = bodyCount == 64 ? ulong.MaxValue : (1ul << bodyCount) - 1ul;
    }

    public int BodyCount => _bodies.Length;
    public int JointCount => _joints.Length;
    public ulong AllBodiesMask { get; }
    public ReadOnlySpan<ArticulatedBodyDescriptor> Bodies => _bodies;
    public ReadOnlySpan<ArticulatedJointDescriptor> Joints => _joints;

    internal ReadOnlySpan<Quaternion> TwistBases => _twistBases;

    /// <summary>Returns the parent body index of <paramref name="bodyIndex"/>, or -1 if it is a root body.</summary>
    public int GetParentBody(int bodyIndex)
    {
        ValidateBodyIndex(bodyIndex);
        return _parentBodies[bodyIndex];
    }

    /// <summary>Returns the joint index connecting <paramref name="bodyIndex"/> to its parent, or -1 if it is a root body.</summary>
    public int GetParentJoint(int bodyIndex)
    {
        ValidateBodyIndex(bodyIndex);
        return _parentJoints[bodyIndex];
    }

    /// <summary>Returns a 64-bit mask containing <paramref name="rootBodyIndex"/> and all its descendant bodies.</summary>
    public ulong GetSubtreeMask(int rootBodyIndex)
    {
        ValidateBodyIndex(rootBodyIndex);
        return _subtreeMasks[rootBodyIndex];
    }

    /// <summary>
    /// Computes the number of joint hops separating <paramref name="bodyA"/> and <paramref name="bodyB"/> in the
    /// rig hierarchy, or -1 if the two bodies lie in disconnected subtrees. Zero heap allocations.
    /// </summary>
    public int GetJointDistance(int bodyA, int bodyB)
    {
        ValidateBodyIndex(bodyA);
        ValidateBodyIndex(bodyB);
        if (bodyA == bodyB)
            return 0;

        var a = bodyA;
        var b = bodyB;
        var hops = 0;

        while (_depth[a] > _depth[b])
        {
            a = _parentBodies[a];
            hops++;
        }
        while (_depth[b] > _depth[a])
        {
            b = _parentBodies[b];
            hops++;
        }
        while (a != b)
        {
            a = _parentBodies[a];
            b = _parentBodies[b];
            hops += 2;
            if (a < 0 || b < 0)
                return -1;
        }
        return hops;
    }

    /// <summary>
    /// Writes all bodies directly connected by a joint to <paramref name="bodyIndex"/> into <paramref name="destination"/>
    /// and returns the number of entries written. Zero heap allocations.
    /// </summary>
    public int GetConnectedBodies(int bodyIndex, Span<int> destination)
    {
        ValidateBodyIndex(bodyIndex);
        var count = 0;
        for (var j = 0; j < _joints.Length && count < destination.Length; j++)
        {
            ref readonly var joint = ref _joints[j];
            if (joint.ParentBodyIndex == bodyIndex)
                destination[count++] = joint.ChildBodyIndex;
            else if (joint.ChildBodyIndex == bodyIndex)
                destination[count++] = joint.ParentBodyIndex;
        }
        return count;
    }

    private void ValidateBodyIndex(int bodyIndex)
    {
        if ((uint)bodyIndex >= (uint)_bodies.Length)
            throw new ArgumentOutOfRangeException(nameof(bodyIndex));
    }

    private static void ValidateBody(in ArticulatedBodyDescriptor body, int index)
    {
        if (!float.IsFinite(body.Mass) || body.Mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(body), $"Body {index} mass must be finite and positive.");
        if (!IsFinite(body.RestLocalPosition))
            throw new ArgumentException($"Body {index} rest position must be finite.");
        if (!IsUnitQuaternion(body.RestLocalOrientation))
            throw new ArgumentException($"Body {index} rest orientation must be a finite unit quaternion.");

        switch (body.ShapeKind)
        {
            case ArticulatedBodyShapeKind.Box:
                if (!IsFinite(body.Dimensions) || body.Dimensions.X <= 0f || body.Dimensions.Y <= 0f || body.Dimensions.Z <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(body), $"Box body {index} requires positive finite dimensions.");
                break;
            case ArticulatedBodyShapeKind.Capsule:
                if (!float.IsFinite(body.Dimensions.X) || body.Dimensions.X <= 0f ||
                    !float.IsFinite(body.Dimensions.Y) || body.Dimensions.Y < 0f)
                    throw new ArgumentOutOfRangeException(nameof(body), $"Capsule body {index} requires positive radius and non-negative cylinder length.");
                break;
            case ArticulatedBodyShapeKind.Sphere:
                if (!float.IsFinite(body.Dimensions.X) || body.Dimensions.X <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(body), $"Sphere body {index} requires a positive finite radius.");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(body), $"Unsupported shape kind {body.ShapeKind}.");
        }
    }

    private static void ValidateJoint(in ArticulatedJointDescriptor joint, int bodyCount, int index)
    {
        if ((uint)joint.ParentBodyIndex >= (uint)bodyCount || (uint)joint.ChildBodyIndex >= (uint)bodyCount)
            throw new ArgumentOutOfRangeException(nameof(joint), $"Joint {index} references an out-of-range body index.");
        if (joint.ParentBodyIndex == joint.ChildBodyIndex)
            throw new ArgumentException($"Joint {index} cannot connect body {joint.ParentBodyIndex} to itself.");
        if (!IsFinite(joint.LocalOffsetA) || !IsFinite(joint.LocalOffsetB))
            throw new ArgumentException($"Joint {index} offsets must be finite.");

        if (joint.HasSwingLimit)
        {
            if (!IsFinite(joint.SwingAxisA) || joint.SwingAxisA.LengthSquared() <= 1e-12f ||
                !IsFinite(joint.SwingAxisB) || joint.SwingAxisB.LengthSquared() <= 1e-12f)
                throw new ArgumentException($"Joint {index} swing axes must be finite and non-zero.");
            if (!float.IsFinite(joint.MaxSwingAngleRadians) || joint.MaxSwingAngleRadians < 0f || joint.MaxSwingAngleRadians > MathF.PI)
                throw new ArgumentOutOfRangeException(nameof(joint), $"Joint {index} swing angle must lie in [0, pi].");
        }

        if (joint.HasTwistLimit)
        {
            if (!IsFinite(joint.TwistAxis) || joint.TwistAxis.LengthSquared() <= 1e-12f ||
                !IsFinite(joint.TwistZeroAxis) || joint.TwistZeroAxis.LengthSquared() <= 1e-12f)
                throw new ArgumentException($"Joint {index} twist axes must be finite and non-zero.");
            if (!float.IsFinite(joint.MinTwistAngleRadians) || !float.IsFinite(joint.MaxTwistAngleRadians) ||
                joint.MinTwistAngleRadians > joint.MaxTwistAngleRadians)
                throw new ArgumentOutOfRangeException(nameof(joint), $"Joint {index} twist limits must be finite with min <= max.");
        }
    }

    private static Quaternion CreateTwistBasis(Vector3 twistAxis, Vector3 zeroAngleAxis)
    {
        var z = Vector3.Normalize(twistAxis);
        var x = zeroAngleAxis - Vector3.Dot(zeroAngleAxis, z) * z;
        if (x.LengthSquared() <= 1e-6f)
        {
            var fallback = MathF.Abs(z.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            x = fallback - Vector3.Dot(fallback, z) * z;
        }
        x = Vector3.Normalize(x);
        var y = Vector3.Normalize(Vector3.Cross(z, x));

        var matrix = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
    }

    internal static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal static bool IsUnitQuaternion(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) &&
        MathF.Abs(q.Length() - 1f) <= 1e-3f;
}
