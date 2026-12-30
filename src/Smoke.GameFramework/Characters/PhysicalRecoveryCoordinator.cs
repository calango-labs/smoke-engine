using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Explicit authority phase tracked by <see cref="PhysicalRecoveryCoordinator"/>.</summary>
public enum PhysicalRecoveryPhase : byte
{
    Animated = 0,
    Physical = 1,
    RecoveringToAnimation = 2
}

/// <summary>Validated spatial placement and geometric orientation plan for recovering a character from physics to animation.</summary>
public readonly record struct PhysicalRecoveryPlan(
    Vector3 ResolvedFeetPosition,
    float PlanarYawRadians,
    RigOrientationResult Orientation,
    CharacterRecoverySpaceResult SpaceResult,
    int SelectedCandidateIndex)
{
    internal PhysicsWorld? World { get; init; }
    internal PhysicsBodyId ReferenceBody { get; init; }
    internal CharacterRecoverySpaceQuery Query { get; init; }
    internal Vector3 Candidate { get; init; }
}

/// <summary>
/// Opt-in, allocation-free coordinator for safe handoff of movement authority between an <see cref="ArticulatedBodyRig"/>
/// and a <see cref="CharacterController"/>. Leaves all gameplay decisions (when to fall, when to recover, which clip to
/// play) to the consumer while ensuring invalid spaces never teleport or prematurely re-enable the controller.
/// </summary>
public sealed class PhysicalRecoveryCoordinator
{
    private float _blendDuration;
    private float _blendElapsed;

    public PhysicalRecoveryPhase Phase { get; private set; } = PhysicalRecoveryPhase.Animated;

    /// <summary>Normalized recovery progress in [0, 1] while <see cref="Phase"/> is <see cref="PhysicalRecoveryPhase.RecoveringToAnimation"/>.</summary>
    public float RecoveryBlendProgress => Phase switch
    {
        PhysicalRecoveryPhase.Animated => 1f,
        PhysicalRecoveryPhase.Physical => 0f,
        PhysicalRecoveryPhase.RecoveringToAnimation => _blendDuration > 1e-5f
            ? SmoothStep(Math.Clamp(_blendElapsed / _blendDuration, 0f, 1f))
            : 1f,
        _ => 0f
    };

    /// <summary>
    /// Transfers movement authority to physics and disables <paramref name="controller"/>'s kinematic contact proxy
    /// so the inactive movement capsule cannot block projectiles, characters, or ragdoll bodies.
    /// </summary>
    public void EnterPhysicalControl(CharacterController? controller)
    {
        controller?.SetContactProxyEnabled(false);
        Phase = PhysicalRecoveryPhase.Physical;
        _blendDuration = 0f;
        _blendElapsed = 0f;
    }

    /// <summary>
    /// Evaluates the rig's geometric orientation and validates spatial clearance for <paramref name="controller"/>
    /// at the reference body's location (plus optional consumer-supplied candidate offsets). Does not mutate
    /// physics state or move <paramref name="controller"/>.
    /// </summary>
    public static bool TryPrepareRecovery(
        PhysicsWorld world,
        ArticulatedBodyRig rig,
        int referenceBodyIndex,
        Vector3 localForwardAxis,
        Vector3 localUpAxis,
        Vector3 worldUp,
        CharacterController controller,
        out PhysicalRecoveryPlan plan,
        ReadOnlySpan<Vector3> candidateOffsets = default,
        Vector3? fallbackPlanarForward = null,
        float groundProbeUpMeters = 0.45f,
        float groundProbeDownMeters = 1.25f)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(controller);

        if (!rig.TryGetBodyId(referenceBodyIndex, out var referenceBody) || !world.IsBodyValid(referenceBody))
        {
            plan = default;
            return false;
        }

        var refState = rig.GetBodyState(referenceBodyIndex);
        var orientation = RigOrientationQuery.Evaluate(
            in refState, localForwardAxis, localUpAxis, worldUp, fallbackPlanarForward);

        var query = CharacterRecoverySpaceQuery.FromControllerSettings(
            controller.Settings,
            ignoredCharacter: controller,
            ignoredNonCollidingGroup: rig.CollisionGroupId,
            groundProbeUpMeters: groundProbeUpMeters,
            groundProbeDownMeters: groundProbeDownMeters);

        query = query with { CapsuleHeight = controller.Height };
        for (var i = 0; i < Math.Max(1, candidateOffsets.Length); i++)
        {
            var candidate = candidateOffsets.IsEmpty ? refState.Position : refState.Position + candidateOffsets[i];
            var space = world.ValidateCharacterRecoverySpace(candidate, in query);
            if (!space.IsValid)
                continue;

            plan = new PhysicalRecoveryPlan(space.ResolvedFeetPosition, orientation.PlanarYawRadians, orientation, space, i)
            {
                World = world,
                ReferenceBody = referenceBody,
                Query = query,
                Candidate = candidate
            };
            return true;
        }

        plan = default;
        return false;
    }

    /// <summary>
    /// Commits a previously validated <see cref="PhysicalRecoveryPlan"/>: repositions <paramref name="controller"/>
    /// to <see cref="PhysicalRecoveryPlan.ResolvedFeetPosition"/>, re-enables its contact proxy, and begins the
    /// recovery blend window. Refuses invalid plans without mutating state.
    /// </summary>
    public bool TryCommitRecoveryStart(
        CharacterController controller,
        in PhysicalRecoveryPlan plan,
        float blendDurationSeconds)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (!float.IsFinite(blendDurationSeconds) || blendDurationSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(blendDurationSeconds));
        if (Phase != PhysicalRecoveryPhase.Physical || !plan.SpaceResult.IsValid ||
            plan.World is not { } world || !world.IsBodyValid(plan.ReferenceBody) ||
            !ReferenceEquals(plan.Query.IgnoredCharacter, controller))
            return false;

        // A collider may have moved into the candidate or the controller may have changed stance.
        var query = plan.Query with { CapsuleHeight = controller.Height };
        var current = world.ValidateCharacterRecoverySpace(plan.Candidate, in query);
        if (!current.IsValid || current.ResolvedFeetPosition != plan.ResolvedFeetPosition)
            return false;

        controller.Teleport(plan.ResolvedFeetPosition);
        controller.SetContactProxyEnabled(true);

        if (blendDurationSeconds <= 1e-5f)
        {
            Phase = PhysicalRecoveryPhase.Animated;
            _blendDuration = 0f;
            _blendElapsed = 0f;
        }
        else
        {
            Phase = PhysicalRecoveryPhase.RecoveringToAnimation;
            _blendDuration = blendDurationSeconds;
            _blendElapsed = 0f;
        }
        return true;
    }

    /// <summary>Advances the recovery transition timer. Returns <c>true</c> once recovery has completed.</summary>
    public bool StepRecovery(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        if (Phase == PhysicalRecoveryPhase.Animated)
            return true;
        if (Phase != PhysicalRecoveryPhase.RecoveringToAnimation)
            return false;

        _blendElapsed += deltaSeconds;
        if (_blendElapsed >= _blendDuration)
        {
            Phase = PhysicalRecoveryPhase.Animated;
            _blendDuration = 0f;
            _blendElapsed = 0f;
            return true;
        }
        return false;
    }

    /// <summary>Cancels an in-progress recovery and cleanly returns movement authority to physics.</summary>
    public void CancelRecoveryToPhysics(CharacterController? controller) => EnterPhysicalControl(controller);

    /// <summary>Resets coordinator state to animated control.</summary>
    public void Reset()
    {
        Phase = PhysicalRecoveryPhase.Animated;
        _blendDuration = 0f;
        _blendElapsed = 0f;
    }

    private static float SmoothStep(float t) => t * t * (3f - 2f * t);
}
