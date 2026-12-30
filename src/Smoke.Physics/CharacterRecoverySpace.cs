using System.Numerics;

namespace Smoke.Physics;

/// <summary>Reason why a candidate character recovery position failed spatial validation.</summary>
public enum CharacterRecoverySpaceFailure : byte
{
    None = 0,
    InvalidInput = 1,
    NoGround = 2,
    SlopeTooSteep = 3,
    BlockedByObstacle = 4
}

/// <summary>Parameters for validating whether an upright character capsule can safely occupy a recovery location.</summary>
public readonly record struct CharacterRecoverySpaceQuery(
    float CapsuleRadius,
    float CapsuleHeight,
    float MinGroundNormalY = 0.7f,
    float GroundProbeUpMeters = 0.45f,
    float GroundProbeDownMeters = 1.25f,
    float ContactSkinMeters = 0.01f,
    CollisionLayer GroundLayerMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic,
    CollisionLayer ObstacleLayerMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic | CollisionLayer.Character | CollisionLayer.Ragdoll,
    bool IgnoreTriggers = true,
    CharacterController? IgnoredCharacter = null,
    uint IgnoredNonCollidingGroup = 0)
{
    /// <summary>Creates a recovery space query derived from an existing <see cref="CharacterControllerSettings"/>.</summary>
    public static CharacterRecoverySpaceQuery FromControllerSettings(
        CharacterControllerSettings settings,
        CharacterController? ignoredCharacter = null,
        uint ignoredNonCollidingGroup = 0,
        float groundProbeUpMeters = 0.45f,
        float groundProbeDownMeters = 1.25f)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return new CharacterRecoverySpaceQuery(
            CapsuleRadius: settings.Radius,
            CapsuleHeight: settings.Height,
            MinGroundNormalY: settings.MinGroundNormalY,
            GroundProbeUpMeters: groundProbeUpMeters,
            GroundProbeDownMeters: groundProbeDownMeters,
            ContactSkinMeters: settings.ContactSkin,
            IgnoredCharacter: ignoredCharacter,
            IgnoredNonCollidingGroup: ignoredNonCollidingGroup);
    }
}

/// <summary>Result of validating a candidate recovery position against the physics world.</summary>
public readonly record struct CharacterRecoverySpaceResult(
    bool IsValid,
    CharacterRecoverySpaceFailure Failure,
    Vector3 ResolvedFeetPosition,
    Vector3 GroundPoint,
    Vector3 GroundNormal,
    float GroundDistance);

public sealed partial class PhysicsWorld
{
    /// <summary>
    /// Validates whether an upright character capsule can be placed safely at <paramref name="candidateFeetPosition"/>
    /// without mutating physics state or moving any controller. Checks ground support, slope limit, and full capsule
    /// clearance while excluding <see cref="CharacterRecoverySpaceQuery.IgnoredCharacter"/> and
    /// <see cref="CharacterRecoverySpaceQuery.IgnoredNonCollidingGroup"/>.
    /// </summary>
    public CharacterRecoverySpaceResult ValidateCharacterRecoverySpace(
        Vector3 candidateFeetPosition,
        in CharacterRecoverySpaceQuery query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (query.IgnoredCharacter is { } character && !character.IsLiveIn(this) ||
            !IsFiniteVector(candidateFeetPosition) ||
            !float.IsFinite(query.CapsuleRadius) || query.CapsuleRadius <= 0f ||
            !float.IsFinite(query.CapsuleHeight) || query.CapsuleHeight <= 2f * query.CapsuleRadius ||
            !float.IsFinite(query.MinGroundNormalY) || query.MinGroundNormalY < -1f || query.MinGroundNormalY > 1f ||
            !float.IsFinite(query.GroundProbeUpMeters) || query.GroundProbeUpMeters < 0f ||
            !float.IsFinite(query.GroundProbeDownMeters) || query.GroundProbeDownMeters <= 0f ||
            !float.IsFinite(query.ContactSkinMeters) || query.ContactSkinMeters < 0f)
        {
            return new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.InvalidInput,
                candidateFeetPosition, default, Vector3.UnitY, float.PositiveInfinity);
        }

        // Probe ground with a slightly inset sphere so vertical walls right beside the capsule do not falsely block ground detection.
        var probeRadius = MathF.Max(0.02f, query.CapsuleRadius * 0.65f);
        var startY = candidateFeetPosition.Y + query.GroundProbeUpMeters + probeRadius;
        var totalDrop = query.GroundProbeUpMeters + query.GroundProbeDownMeters;
        var probeOrigin = new Vector3(candidateFeetPosition.X, startY, candidateFeetPosition.Z);
        var probeDisplacement = new Vector3(0f, -totalDrop, 0f);

        if (!SweepSphereFiltered(
                probeOrigin,
                probeRadius,
                probeDisplacement,
                query.GroundLayerMask,
                query.IgnoreTriggers,
                query.IgnoredCharacter,
                query.IgnoredNonCollidingGroup,
                out var fraction,
                out var hitLocation,
                out var hitNormal,
                out var startsOverlapping))
        {
            return new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.NoGround,
                candidateFeetPosition, default, Vector3.UnitY, float.PositiveInfinity);
        }

        if (startsOverlapping)
        {
            return new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.BlockedByObstacle,
                candidateFeetPosition, default, Vector3.UnitY, 0f);
        }

        if (hitNormal.Y < query.MinGroundNormalY)
        {
            return new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.SlopeTooSteep,
                candidateFeetPosition, hitLocation, hitNormal, fraction * totalDrop);
        }

        var sphereCenterY = startY - fraction * totalDrop;
        var groundY = MathF.Max(hitLocation.Y, sphereCenterY - probeRadius);
        var resolvedFeet = new Vector3(candidateFeetPosition.X, groundY + query.ContactSkinMeters, candidateFeetPosition.Z);
        var groundDistance = MathF.Abs(candidateFeetPosition.Y - groundY);

        // Shrink capsule radius slightly by contact skin for clearance check so resting on the floor itself does not false-positive.
        var clearanceRadius = MathF.Max(0.01f, query.CapsuleRadius - query.ContactSkinMeters);
        var halfLength = MathF.Max(0f, (query.CapsuleHeight - 2f * query.CapsuleRadius) * 0.5f);
        var capsuleCenter = resolvedFeet + new Vector3(0f, query.CapsuleHeight * 0.5f + query.ContactSkinMeters, 0f);

        if (CheckCapsuleOverlap(
                capsuleCenter,
                clearanceRadius,
                halfLength,
                query.ObstacleLayerMask,
                query.IgnoreTriggers,
                query.IgnoredCharacter,
                ignoredBody: null,
                query.IgnoredNonCollidingGroup))
        {
            return new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.BlockedByObstacle,
                resolvedFeet, hitLocation, hitNormal, groundDistance);
        }

        return new CharacterRecoverySpaceResult(true, CharacterRecoverySpaceFailure.None,
            resolvedFeet, hitLocation, hitNormal, groundDistance);
    }

    /// <summary>
    /// Evaluates an ordered list of candidate feet positions and returns the first spatially valid recovery space.
    /// Zero heap allocations. Does not mutate physics state.
    /// </summary>
    public bool TryFindValidRecoverySpace(
        ReadOnlySpan<Vector3> candidateFeetPositions,
        in CharacterRecoverySpaceQuery query,
        out CharacterRecoverySpaceResult result,
        out int selectedIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var i = 0; i < candidateFeetPositions.Length; i++)
        {
            var check = ValidateCharacterRecoverySpace(candidateFeetPositions[i], in query);
            if (check.IsValid)
            {
                result = check;
                selectedIndex = i;
                return true;
            }
        }

        result = new CharacterRecoverySpaceResult(false, CharacterRecoverySpaceFailure.BlockedByObstacle,
            default, default, Vector3.UnitY, float.PositiveInfinity);
        selectedIndex = -1;
        return false;
    }
}
