using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>One body part of a <see cref="RagdollShape"/>, in metres, measured on a character that stands up and looks along +Z.</summary>
/// <param name="Joint">The joint that holds the part: the hips, lower spine, neck, shoulder, elbow, hip or knee. For the pelvis, its lower end.</param>
/// <param name="End">The far end: the top of the pelvis, chest and head, or the elbow, hand, knee and sole.</param>
/// <param name="HalfWidth">Half the width of the pelvis and chest, or the radius of the other parts.</param>
/// <param name="HalfDepth">Half the thickness from front to back. Only the pelvis and chest use it.</param>
public readonly record struct RagdollSegment(Vector3 Joint, Vector3 End, float HalfWidth, float HalfDepth = 0f)
{
    /// <summary>How far the foot of a shin reaches in front of it. Zero gives the foot no collider. Other parts ignore it.</summary>
    public float FootLength { get; init; }
}

/// <summary>
/// The size, mass and joints of the body that a <see cref="RagdollRig"/> simulates. Immutable, so characters with the same body share one.
/// </summary>
public sealed class RagdollShape
{
    /// <summary>The parent of each part except the pelvis, in the order of <see cref="RagdollBone"/>.</summary>
    private static readonly RagdollBone[] s_parents =
    [
        RagdollBone.Pelvis, RagdollBone.Pelvis, RagdollBone.Chest, RagdollBone.Chest, RagdollBone.LeftUpperArm, RagdollBone.Chest,
        RagdollBone.RightUpperArm, RagdollBone.Pelvis, RagdollBone.LeftThigh, RagdollBone.Pelvis, RagdollBone.RightThigh
    ];

    // Kilograms per cubic metre of each part's collider. The colliders are simpler than the body, so these are not densities of tissue.
    private static readonly float[] s_densities = [1130f, 750f, 625f, 950f, 1000f, 950f, 1000f, 1290f, 1130f, 1290f, 1130f];

    private readonly RagdollSegment[] _segments;
    private readonly BoneShape[] _bones = new BoneShape[RagdollRig.BoneCount];

    /// <param name="segments">One segment per <see cref="RagdollBone"/>, in its order. The limbs can have any direction.</param>
    /// <param name="mass">The total mass in kilograms. By default it follows from the volume of the parts.</param>
    /// <exception cref="ArgumentException">A part is missing, or has no length or thickness.</exception>
    public RagdollShape(ReadOnlySpan<RagdollSegment> segments, float? mass = null)
    {
        if (segments.Length != RagdollRig.BoneCount)
            throw new ArgumentException($"Expected {RagdollRig.BoneCount} segments.", nameof(segments));
        if (mass is { } requested)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(requested, nameof(mass));
        _segments = segments.ToArray();
        for (var i = 0; i < _segments.Length; i++)
            _bones[i] = Measure((RagdollBone)i, in _segments[i]);

        var massScale = mass is { } total ? total / _bones.Sum(static bone => bone.Mass) : 1f;
        for (var i = 0; i < _bones.Length; i++)
        {
            ref var bone = ref _bones[i];
            bone.Mass *= massScale;
            bone.JointInBone = ToLocal(_segments[i].Joint, in bone);
            if (i > 0)
            {
                ref readonly var parent = ref _bones[(int)s_parents[i]];
                bone.JointInParent = ToLocal(_segments[i].Joint, in parent);
                // Without a pose, the body stands with its limbs hanging down.
                bone.StandingPosition = parent.StandingPosition + bone.JointInParent - bone.JointInBone;
            }
            else
                bone.StandingPosition = bone.Center;
            Mass += bone.Mass;
        }

        var sole = MathF.Min(Bottom(RagdollBone.LeftShin), Bottom(RagdollBone.RightShin));
        ref readonly var head = ref _bones[(int)RagdollBone.Head];
        Height = head.StandingPosition.Y + head.HalfHeight - sole;
        for (var i = 0; i < _bones.Length; i++)
            _bones[i].StandingPosition.Y -= sole;

        float Bottom(RagdollBone bone) => _bones[(int)bone].StandingPosition.Y - _bones[(int)bone].HalfHeight;
    }

    /// <summary>An adult of average build, 1.77 m tall and 78 kg.</summary>
    public static RagdollShape Average { get; } = new(
    [
        new(new(0f, 0.87f, 0f), new(0f, 1.05f, 0f), 0.15f, 0.11f),
        new(new(0f, 1.085f, 0f), new(0f, 1.46f, 0f), 0.17f, 0.11f),
        new(new(0f, 1.47f, 0f), new(0f, 1.77f, 0f), 0.105f),
        new(new(0.23f, 1.43f, 0f), new(0.23f, 1.14f, 0f), 0.055f),
        new(new(0.23f, 1.14f, 0f), new(0.23f, 0.84f, 0f), 0.048f),
        new(new(-0.23f, 1.43f, 0f), new(-0.23f, 1.14f, 0f), 0.055f),
        new(new(-0.23f, 1.14f, 0f), new(-0.23f, 0.84f, 0f), 0.048f),
        new(new(0.105f, 0.88f, 0f), new(0.105f, 0.45f, 0f), 0.075f),
        new(new(0.105f, 0.45f, 0f), new(0.105f, 0f, 0f), 0.06f) { FootLength = 0.17f },
        new(new(-0.105f, 0.88f, 0f), new(-0.105f, 0.45f, 0f), 0.075f),
        new(new(-0.105f, 0.45f, 0f), new(-0.105f, 0f, 0f), 0.06f) { FootLength = 0.17f }
    ]);

    /// <summary>The measured segments, in the order of <see cref="RagdollBone"/>. Change a copy to adjust the body.</summary>
    public ReadOnlySpan<RagdollSegment> Segments => _segments;
    /// <summary>The total mass in kilograms.</summary>
    public float Mass { get; }
    /// <summary>The standing height in metres.</summary>
    public float Height { get; }

    internal ref readonly BoneShape this[int bone] => ref _bones[bone];

    /// <summary>The torque needed to move this body like the average one. Torque against gravity grows with mass and length.</summary>
    internal float Strength => Mass * Height / (78f * 1.77f);

    /// <summary>The frame of a part's collider on the measured character. Limbs hang along their -Y axis and look along +Z.</summary>
    public Matrix4x4 GetBoneFrame(RagdollBone bone)
    {
        ref readonly var shape = ref _bones[(int)bone];
        return Matrix4x4.CreateFromQuaternion(shape.Orientation) with { Translation = shape.Center };
    }

    private static Vector3 ToLocal(Vector3 point, in BoneShape bone) =>
        Vector3.Transform(point - bone.Center, Quaternion.Conjugate(bone.Orientation));

    private static BoneShape Measure(RagdollBone bone, in RagdollSegment segment)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(segment.Joint);
        ArgumentOutOfRangeException.ThrowIfNotFinite(segment.End);
        var length = Vector3.Distance(segment.Joint, segment.End);
        var isTrunk = bone <= RagdollBone.Chest;
        if (!(length > 1e-3f && segment.HalfWidth > 1e-3f && float.IsFinite(segment.HalfWidth)) ||
            isTrunk && !(segment.HalfDepth > 1e-3f && float.IsFinite(segment.HalfDepth)))
            throw new ArgumentException($"The {bone} needs a length and a thickness of more than a millimetre.");

        var result = new BoneShape { Center = (segment.Joint + segment.End) * 0.5f, Orientation = Quaternion.Identity };
        float volume;
        if (isTrunk)
        {
            result.HalfExtents = new(segment.HalfWidth, length * 0.5f, segment.HalfDepth);
            volume = 8f * segment.HalfWidth * result.HalfExtents.Y * segment.HalfDepth;
        }
        else
        {
            // A capsule cannot be thicker than long.
            result.Radius = MathF.Min(segment.HalfWidth, length * 0.49f);
            result.CylinderLength = length - 2f * result.Radius;
            volume = MathF.PI * result.Radius * result.Radius * (result.CylinderLength + result.Radius * 4f / 3f);
        }
        if (bone is RagdollBone.LeftShin or RagdollBone.RightShin)
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(segment.FootLength);
            result.FootLength = segment.FootLength;
        }
        if (bone > RagdollBone.Head)
        {
            var up = (segment.Joint - segment.End) / length;
            // A limb that already points forward looks up instead.
            var reference = MathF.Abs(up.Z) < 0.95f ? Vector3.UnitZ : Vector3.UnitY;
            var forward = Vector3.Normalize(reference - up * Vector3.Dot(reference, up));
            var right = Vector3.Cross(up, forward);
            result.Orientation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new(
                right.X, right.Y, right.Z, 0f, up.X, up.Y, up.Z, 0f, forward.X, forward.Y, forward.Z, 0f, 0f, 0f, 0f, 1f)));
        }
        result.Mass = volume * s_densities[(int)bone];
        return result;
    }

    internal struct BoneShape
    {
        /// <summary>Of a box. Zero for a capsule.</summary>
        public Vector3 HalfExtents;
        public float Radius;
        public float CylinderLength;
        public float FootLength;
        public float Mass;
        public Vector3 Center;
        public Quaternion Orientation;
        public Vector3 JointInBone;
        public Vector3 JointInParent;
        public Vector3 StandingPosition;

        /// <summary>A flat box on the sole, from the middle of the leg to the toes.</summary>
        public readonly (Vector3 Size, Vector3 Offset) Foot =>
            (new(Radius * 1.4f, Radius * 0.8f, FootLength), new(0f, Radius * 0.4f - HalfHeight, FootLength * 0.5f));

        public readonly float HalfHeight => Radius > 0f ? Radius + CylinderLength * 0.5f : HalfExtents.Y;
    }
}
