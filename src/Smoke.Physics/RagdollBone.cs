using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Physics;

/// <summary>Anatomical rigid-body segments of an articulated 11-bone humanoid active ragdoll.</summary>
public enum RagdollBone : byte
{
    Pelvis = 0,
    Chest = 1,
    Head = 2,
    LeftUpperArm = 3,
    LeftForearm = 4,
    RightUpperArm = 5,
    RightForearm = 6,
    LeftThigh = 7,
    LeftShin = 8,
    RightThigh = 9,
    RightShin = 10
}

/// <summary>Initial world pose and anatomical pivot for a simulated segment.</summary>
public readonly record struct RagdollBonePose(PhysicsBodyState Body, Vector3 JointPosition);

/// <summary>Resting torso orientation detected once a fallen ragdoll settles on terrain.</summary>
public enum RagdollLyingOrientation : byte
{
    None = 0,
    FaceUp = 1,
    FaceDown = 2
}

/// <summary>Fixed-size inline buffer storing per-bone motor stiffness multipliers without heap allocations.</summary>
[InlineArray(RagdollMotorProfile.BoneCount)]
public struct RagdollBoneMultipliers
{
    private float _element;
}

/// <summary>Zero-allocation motor strength, spring compliance, and per-limb modulation parameters for an active ragdoll.</summary>
public struct RagdollMotorProfile
{
    public const int BoneCount = 11;

    public float GlobalStrength;
    public float SpringFrequency;
    public float DampingRatio;
    /// <summary>For an average adult. The rig scales it with the mass and height of its <see cref="RagdollShape"/>.</summary>
    public float MaxTorque;
    public float MaximumSpeed;
    public RagdollBoneMultipliers BoneMultipliers;

    /// <summary>Gets the per-bone stiffness multiplier in [0, 2] for <paramref name="bone"/>.</summary>
    public readonly float GetMultiplier(RagdollBone bone)
    {
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        ReadOnlySpan<float> span = BoneMultipliers;
        return span[index];
    }

    /// <summary>Sets the per-bone stiffness multiplier (clamped to [0, 2]) for <paramref name="bone"/>.</summary>
    public void SetMultiplier(RagdollBone bone, float value)
    {
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Multiplier must be finite.");
        Span<float> span = BoneMultipliers;
        span[index] = Math.Clamp(value, 0f, 2f);
    }

    /// <summary>Creates a motor profile with uniform per-bone multipliers set to 1.0.</summary>
    public static RagdollMotorProfile CreateUniform(
        float globalStrength,
        float springFrequency,
        float dampingRatio,
        float maxTorque,
        float maximumSpeed = 18f)
    {
        var profile = new RagdollMotorProfile
        {
            GlobalStrength = Math.Clamp(globalStrength, 0f, 1f),
            SpringFrequency = MathF.Max(0.5f, springFrequency),
            DampingRatio = MathF.Max(0.05f, dampingRatio),
            MaxTorque = MathF.Max(0f, maxTorque),
            MaximumSpeed = MathF.Max(0f, maximumSpeed)
        };
        Span<float> multipliers = profile.BoneMultipliers;
        multipliers.Fill(1f);
        return profile;
    }

    /// <summary>Crisp muscle tracking suited for active locomotion and upper-body hit recovery.</summary>
    public static RagdollMotorProfile ActiveLocomotion => CreateUniform(1.0f, 14f, 0.9f, 180f, 20f);

    /// <summary>Reduced tone for staggered or unbalanced reactions.</summary>
    public static RagdollMotorProfile Staggered => CreateUniform(0.55f, 9f, 0.85f, 95f, 16f);

    /// <summary>Weak residual muscle tension used during stumble-to-death collapse.</summary>
    public static RagdollMotorProfile Dying => CreateUniform(0.25f, 5f, 0.8f, 40f, 12f);

    /// <summary>Unpowered passive ragdoll profile with zero motor torque.</summary>
    public static RagdollMotorProfile Limp => CreateUniform(0f, 1f, 1f, 0f, 0f);
}
