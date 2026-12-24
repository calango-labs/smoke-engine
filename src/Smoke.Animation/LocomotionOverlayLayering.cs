using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>How <see cref="LocomotionOverlayLayering"/> combines one joint of an upper-body overlay with locomotion.</summary>
public enum OverlayJointRole : byte
{
    /// <summary>The overlay's offset from the rest pose is added on top of locomotion (torso, head, clavicles).</summary>
    Additive,

    /// <summary>The joint takes the locomotion pose unchanged (a free arm).</summary>
    Locomotion,

    /// <summary>The overlay pose plus a share of the locomotion swing around its running average (a carrying arm).</summary>
    Secondary,

    /// <summary>The overlay pose unchanged (a hand holding a weapon at a fixed angle).</summary>
    Overlay
}

/// <summary>
/// Layers a one-handed carry pose (a melee weapon, a tool) over walk and run cycles, per joint, the way overlay
/// systems such as Unreal's Advanced Locomotion System do: the overlay's torso offset is added to locomotion, the free
/// arm keeps the locomotion swing, and the carrying arm holds the overlay pose while taking part of the locomotion
/// arm's secondary motion. Secondary motion is the locomotion rotation relative to its running average, so only the
/// stride's swing is added, whatever gait or clip plays. Overriding the upper body with a static pose instead leaves it
/// frozen on top of moving legs.
/// </summary>
/// <remarks>Rotations are layered in each joint's local space; translations come from locomotion. Allocation-free.</remarks>
public sealed class LocomotionOverlayLayering
{
    private readonly OverlayJointRole[] _roles;
    private readonly Quaternion[] _restInverse;
    private readonly Quaternion[] _average;
    private readonly int[] _secondaryJoints;
    private bool _hasAverage;

    /// <param name="skeleton">The skeleton both poses use.</param>
    /// <param name="roles">One role per joint.</param>
    /// <param name="secondaryWeight">Share of the locomotion swing a <see cref="OverlayJointRole.Secondary"/> joint takes, in [0, 1].</param>
    /// <param name="averageSeconds">Time constant of the running average the swing is measured against.</param>
    public LocomotionOverlayLayering(Skeleton skeleton, ReadOnlySpan<OverlayJointRole> roles, float secondaryWeight = 0.5f,
        float averageSeconds = 0.6f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (roles.Length != skeleton.JointCount)
            throw new ArgumentException("Expected one role per joint.", nameof(roles));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(secondaryWeight);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(averageSeconds);

        _roles = roles.ToArray();
        SecondaryWeight = secondaryWeight;
        AverageSeconds = averageSeconds;
        _restInverse = new Quaternion[roles.Length];
        _average = new Quaternion[roles.Length];
        var rest = skeleton.RestPose;
        var secondary = new List<int>();
        for (var joint = 0; joint < roles.Length; joint++)
        {
            _restInverse[joint] = Quaternion.Inverse(Quaternion.Normalize(rest[joint].Rotation));
            if (roles[joint] == OverlayJointRole.Secondary)
                secondary.Add(joint);
        }
        _secondaryJoints = secondary.ToArray();
    }

    public float SecondaryWeight { get; }
    public float AverageSeconds { get; }
    public ReadOnlySpan<OverlayJointRole> Roles => _roles;

    /// <summary>Forgets the running average, for example after a teleport or a change of character.</summary>
    public void Reset() => _hasAverage = false;

    /// <summary>
    /// Combines <paramref name="overlay"/> (the carry pose, sampled over the rest pose) with <paramref name="locomotion"/>
    /// in place and advances the running average by <paramref name="deltaSeconds"/>.
    /// </summary>
    public void Apply(ReadOnlySpan<JointTransform> locomotion, Span<JointTransform> overlay, float deltaSeconds)
    {
        if (locomotion.Length != _roles.Length || overlay.Length != _roles.Length)
            throw new ArgumentException("Poses must match the skeleton the layering was built for.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        UpdateAverage(locomotion, deltaSeconds);
        for (var joint = 0; joint < _roles.Length; joint++)
        {
            var loco = locomotion[joint];
            var pose = overlay[joint];
            var rotation = _roles[joint] switch
            {
                OverlayJointRole.Additive => loco.Rotation * (_restInverse[joint] * pose.Rotation),
                OverlayJointRole.Locomotion => loco.Rotation,
                OverlayJointRole.Secondary => Swing(joint, loco.Rotation) * pose.Rotation,
                _ => pose.Rotation
            };
            overlay[joint] = _roles[joint] == OverlayJointRole.Overlay
                ? pose
                : new JointTransform(loco.Translation, Quaternion.Normalize(rotation), loco.Scale);
        }
    }

    /// <summary>The share of the locomotion rotation away from its running average, applied in the parent's frame.</summary>
    private Quaternion Swing(int joint, Quaternion locomotion)
    {
        var deviation = Quaternion.Normalize(locomotion * Quaternion.Inverse(_average[joint]));
        return Quaternion.Slerp(Quaternion.Identity, deviation, SecondaryWeight);
    }

    private void UpdateAverage(ReadOnlySpan<JointTransform> locomotion, float deltaSeconds)
    {
        if (!_hasAverage)
        {
            foreach (var joint in _secondaryJoints)
                _average[joint] = Quaternion.Normalize(locomotion[joint].Rotation);
            _hasAverage = true;
            return;
        }

        var follow = 1f - MathF.Exp(-deltaSeconds / AverageSeconds);
        foreach (var joint in _secondaryJoints)
            _average[joint] = Quaternion.Normalize(Quaternion.Slerp(_average[joint], locomotion[joint].Rotation, follow));
    }
}
