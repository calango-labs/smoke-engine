using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Type of obstacle traversal currently active for the player capsule.</summary>
public enum VaultKind : byte
{
    None = 0,
    Vault = 1,
    Mantle = 2
}

/// <summary>World-space hand support and foot clearance contacts during an active vault or ledge mantle.</summary>
public readonly record struct VaultWorldContacts(
    bool HasLeftHand,
    Vector3 LeftHandWorld,
    float LeftHandWeight,
    bool HasRightHand,
    Vector3 RightHandWorld,
    float RightHandWeight,
    bool HasFootClearance,
    float LeftFootMinYWorld,
    float RightFootMinYWorld,
    float FootWeight,
    float CrestSupportWeight = 0f,
    float CrestY = 0f);

/// <summary>
/// Allocation-free obstacle vault and ledge mantle controller supporting both authored vault markers
/// and generic static-geometry raycast probes in <see cref="IRaycastSource"/>.
/// </summary>
public struct PlayerVaultController
{
    private const float MaxAuthoredApproachDistanceMeters = 1.45f;
    private const float MinFacingDot = 0.45f;
    private const float MinObstacleHeightMeters = 0.38f;
    private const float MaxObstacleHeightMeters = 2.95f;
    private const float MaxVaultObstacleHeightMeters = 1.12f;
    private const float MinTopSurfaceNormalY = 0.65f;
    private const float MaxWallFaceNormalY = 0.45f;
    private const float ApexClearanceMeters = 0.18f;
    private const float VaultCrossStart = 0.30f;
    private const float VaultCrossEnd = 0.70f;
    private const float MantleDropStart = 0.72f;

    private Vector2 _wallFaceXZ;
    private Vector2 _topEdgeXZ;
    private Vector2 _farClearXZ;

    public bool IsActive { get; private set; }
    public VaultKind Kind { get; private set; }
    public float Progress { get; private set; }
    public float DurationSeconds { get; private set; }
    public Vector3 Start { get; private set; }
    public Vector3 Apex { get; private set; }
    public Vector3 End { get; private set; }
    public float HeadingYaw { get; private set; }
    public float ObstacleHeight { get; private set; }
    public float TopY { get; private set; }
    public bool DropsToFarSide { get; private set; }
    public readonly Vector2 WallFaceXZ => _wallFaceXZ;
    public readonly Vector2 TopEdgeXZ => _topEdgeXZ;

    /// <summary>
    /// Attempts to start a vault across an authored fence/barrier centered at <paramref name="vaultCenter"/>.
    /// </summary>
    public bool TryBeginAuthoredVault(
        Vector3 feet,
        Vector3 forward,
        Vector3 vaultCenter,
        Vector2 vaultNormal,
        float vaultDepth,
        float vaultHeight,
        float landingGroundY,
        float speedScale = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(feet);
        ArgumentOutOfRangeException.ThrowIfNotFinite(forward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(vaultCenter);
        ArgumentOutOfRangeException.ThrowIfNotFinite(vaultNormal);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(vaultDepth);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(vaultHeight);
        ArgumentOutOfRangeException.ThrowIfNotFinite(landingGroundY);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(speedScale);

        if (IsActive)
            return false;

        var toVault = new Vector2(vaultCenter.X - feet.X, vaultCenter.Z - feet.Z);
        if (toVault.LengthSquared() > MaxAuthoredApproachDistanceMeters * MaxAuthoredApproachDistanceMeters)
            return false;

        var baseY = vaultCenter.Y - vaultHeight * 0.5f;
        if (MathF.Abs(baseY - feet.Y) > 0.85f || MathF.Abs(landingGroundY - feet.Y) > 1.25f)
            return false;

        var fwdXZ = new Vector2(forward.X, forward.Z);
        var normSq = vaultNormal.LengthSquared();
        if (fwdXZ.LengthSquared() < 1e-6f || normSq < 1e-6f)
            return false;

        fwdXZ = Vector2.Normalize(fwdXZ);
        var unitNormal = vaultNormal / MathF.Sqrt(normSq);
        var dot = Vector2.Dot(fwdXZ, unitNormal);
        if (MathF.Abs(dot) < MinFacingDot || Vector2.Dot(toVault, fwdXZ) < -0.15f)
            return false;

        var crossDir = dot >= 0f ? unitNormal : -unitNormal;
        var exitOffset = crossDir * (vaultDepth * 0.5f + 0.55f);
        var end = new Vector3(vaultCenter.X + exitOffset.X, landingGroundY, vaultCenter.Z + exitOffset.Y);
        var mid = Vector3.Lerp(feet, end, 0.5f);
        var topY = vaultCenter.Y + vaultHeight * 0.5f;
        var apexY = MathF.Max(MathF.Max(feet.Y, end.Y), topY) + ApexClearanceMeters;

        Begin(VaultKind.Vault, feet, new Vector3(mid.X, apexY, mid.Z), end,
            0.48f / Math.Clamp(speedScale, 0.5f, 1.5f), crossDir,
            obstacleHeight: vaultHeight, topY: topY, dropsToFarSide: true,
            wallFaceXZ: new Vector2(feet.X, feet.Z), topEdgeXZ: new Vector2(mid.X, mid.Z));
        return true;
    }

    /// <summary>
    /// Probes static physics colliders ahead of the player to initiate either a clean vault over a low barrier
    /// or a climbable ledge mantle onto an elevated surface.
    /// </summary>
    public bool TryBeginPhysicsTraversal(
        Vector3 feet,
        Vector3 forward,
        IPhysicsReadView physics,
        float capsuleRadius,
        float capsuleHeight,
        float speedScale,
        out VaultKind kind)
    {
        ArgumentNullException.ThrowIfNull(physics);
        ArgumentOutOfRangeException.ThrowIfNotFinite(feet);
        ArgumentOutOfRangeException.ThrowIfNotFinite(forward);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(capsuleRadius);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(capsuleHeight);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(speedScale);

        kind = VaultKind.None;
        if (IsActive)
            return false;

        var fwdXZ = new Vector2(forward.X, forward.Z);
        if (fwdXZ.LengthSquared() < 1e-6f)
            return false;

        fwdXZ = Vector2.Normalize(fwdXZ);
        var fwd3 = new Vector3(fwdXZ.X, 0f, fwdXZ.Y);
        var maxForwardDist = capsuleRadius + 0.95f;

        if (!TryProbeObstacleFront(physics, feet, fwd3, maxForwardDist, out var frontHit))
            return false;

        if (!TryFindObstacleTop(physics, feet, fwdXZ, fwd3, maxForwardDist, frontHit.Position, out var topHit, out var topProbeXZ))
            return false;

        var topY = topHit.Position.Y;
        var obstacleHeight = topY - feet.Y;
        if (obstacleHeight < MinObstacleHeightMeters || obstacleHeight > MaxObstacleHeightMeters)
            return false;

        var headroomDistance = capsuleHeight * 0.80f;
        if (physics.Raycast(new Vector3(topProbeXZ.X, topY + 0.10f, topProbeXZ.Y), Vector3.UnitY,
                headroomDistance, CollisionLayer.WorldStatic, out _))
            return false;

        if (physics.Raycast(new Vector3(feet.X, topY + 0.25f, feet.Z), fwd3,
                capsuleRadius + 0.65f, CollisionLayer.WorldStatic, out _))
            return false;

        var clampedSpeedScale = Math.Clamp(speedScale, 0.5f, 1.5f);
        var startXZ = new Vector2(feet.X, feet.Z);
        var frontXZ = new Vector2(frontHit.Position.X, frontHit.Position.Z);
        var facing = -Vector3.Dot(fwd3, frontHit.Normal);
        if (facing < MinFacingDot)
            return false;
        var mantleHeading = Vector2.Normalize(new Vector2(-frontHit.Normal.X, -frontHit.Normal.Z));
        var clearance = (capsuleRadius + 0.06f) / facing;
        var wallApproach = MathF.Max(0f, Vector2.Dot(frontXZ - startXZ, fwdXZ) - clearance);
        var wallFaceXZ = startXZ + fwdXZ * wallApproach;
        var nearLipXZ = frontXZ + fwdXZ * 0.06f;

        var isLowVault = obstacleHeight <= MaxVaultObstacleHeightMeters;
        if (TryFindVaultLanding(physics, feet, fwdXZ, fwd3, frontHit.Position, topY, isLowVault ? 0f : clearance,
                out var farGroundY, out var farXZ))
        {
            var end = new Vector3(farXZ.X, farGroundY + 0.02f, farXZ.Y);
            if (isLowVault)
            {
                var mid = Vector3.Lerp(feet, end, 0.5f);
                var apex = new Vector3(mid.X, MathF.Max(MathF.Max(feet.Y, end.Y), topY) + ApexClearanceMeters, mid.Z);
                kind = VaultKind.Vault;
                Begin(kind, feet, apex, end, 0.50f / clampedSpeedScale, fwdXZ,
                    obstacleHeight, topY, dropsToFarSide: true, wallFaceXZ, new Vector2(mid.X, mid.Z));
                return true;
            }

            var farLipXZ = FindFarLip(physics, nearLipXZ, farXZ, topY);
            var farClearXZ = farLipXZ + fwdXZ * clearance;
            var climbApex = new Vector3(farClearXZ.X, topY + 0.06f, farClearXZ.Y);
            var climbDuration = (obstacleHeight >= 1.85f ? 1.65f : 1.25f) / clampedSpeedScale;
            var gravity = physics.Gravity.Y < 0f ? -physics.Gravity.Y : 9.81f;
            var fallDuration = MathF.Sqrt(2f * (climbApex.Y - end.Y) / gravity);
            climbDuration = MathF.Max(climbDuration, fallDuration / (1f - MantleDropStart));
            kind = VaultKind.Mantle;
            Begin(kind, feet, climbApex, end, climbDuration, mantleHeading,
                obstacleHeight, topY, dropsToFarSide: true, wallFaceXZ, nearLipXZ);
            _farClearXZ = farClearXZ;
            return true;
        }

        var mantleXZ = frontXZ + fwdXZ * (clearance + 0.16f);
        if (!physics.Raycast(new Vector3(mantleXZ.X, topY + 0.35f, mantleXZ.Y), -Vector3.UnitY,
                0.45f, CollisionLayer.WorldStatic, out var standHit) || standHit.Normal.Y < MinTopSurfaceNormalY)
            return false;
        var mantleEndY = standHit.Position.Y + 0.02f;

        var mantleHorizontal = new Vector3(mantleXZ.X - feet.X, 0f, mantleXZ.Y - feet.Z);
        var mantleDist = mantleHorizontal.Length();
        if (mantleDist > 1e-4f &&
            physics.Raycast(new Vector3(feet.X, topY + 0.35f, feet.Z), mantleHorizontal / mantleDist,
                mantleDist + capsuleRadius * 0.5f, CollisionLayer.WorldStatic, out _))
            return false;

        var mantleEnd = new Vector3(mantleXZ.X, mantleEndY, mantleXZ.Y);
        var mantleApex = new Vector3(mantleXZ.X, MathF.Max(feet.Y, mantleEndY) + 0.04f, mantleXZ.Y);
        var baseDuration = obstacleHeight >= 1.85f ? 1.50f : obstacleHeight > MaxVaultObstacleHeightMeters ? 1.05f : 0.75f;
        kind = VaultKind.Mantle;
        Begin(kind, feet, mantleApex, mantleEnd, baseDuration / clampedSpeedScale, mantleHeading,
            obstacleHeight, topY, dropsToFarSide: false, wallFaceXZ, nearLipXZ);
        return true;
    }

    /// <summary>Advances the traversal, sweeping the capsule along the trajectory.</summary>
    public Vector3 MoveCharacter(CharacterController character, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(character);
        if (!IsActive)
            return character.State.Position;

        var lowVault = Kind == VaultKind.Vault;
        var previousProgress = Progress;
        Step(deltaSeconds, out var next);
        if (lowVault)
        {
            // Sweep the path around each corner even when one step spans multiple phases.
            foreach (var corner in (ReadOnlySpan<float>)[VaultCrossStart, VaultCrossEnd])
            {
                if (previousProgress >= corner || Progress <= corner)
                    continue;
                var segmentSeconds = (corner - previousProgress) * DurationSeconds;
                var cornerPosition = (corner == VaultCrossStart ? Start : End) with { Y = Apex.Y };
                if (!character.TryMoveAlong(cornerPosition, segmentSeconds))
                {
                    Cancel();
                    return character.State.Position;
                }
                deltaSeconds -= segmentSeconds;
                previousProgress = corner;
            }
        }
        if (deltaSeconds > 0f && !character.TryMoveAlong(next, deltaSeconds))
            Cancel();
        return character.State.Position;
    }

    /// <summary>Advances the active vault or mantle curve and outputs the target feet position.</summary>
    public bool Step(float deltaSeconds, out Vector3 position)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (!IsActive)
        {
            position = End;
            return false;
        }

        var step = DurationSeconds > 0f ? deltaSeconds / DurationSeconds : 1f;
        Progress = Math.Clamp(Progress + step, 0f, 1f);
        if (Progress >= 1f)
        {
            position = End;
            IsActive = false;
            Kind = VaultKind.None;
            Progress = 1f;
            return false;
        }

        var t = Progress;
        if (Kind == VaultKind.Mantle)
        {
            position = EvaluateMantlePosition(t);
            return true;
        }

        var startAbove = Start with { Y = Apex.Y };
        var endAbove = End with { Y = Apex.Y };
        // Raise the entire capsule above the obstacle before crossing, then descend on the far side.
        position = t < VaultCrossStart ? Vector3.Lerp(Start, startAbove, t / VaultCrossStart)
            : t < VaultCrossEnd ? Vector3.Lerp(startAbove, endAbove, (t - VaultCrossStart) / (VaultCrossEnd - VaultCrossStart))
            : Vector3.Lerp(endAbove, End, (t - VaultCrossEnd) / (1f - VaultCrossEnd));
        return true;
    }

    /// <summary>Aborts an active traversal immediately.</summary>
    public void Cancel()
    {
        IsActive = false;
        Kind = VaultKind.None;
        Progress = 0f;
        DurationSeconds = 0f;
        ObstacleHeight = 0f;
        TopY = 0f;
        DropsToFarSide = false;
        _wallFaceXZ = default;
        _topEdgeXZ = default;
        _farClearXZ = default;
    }

    /// <summary>
    /// Computes deterministic world-space hand lip contacts and minimum foot clearance height for
    /// Two-Bone IK refinement during an active vault or mantle.
    /// </summary>
    public readonly VaultWorldContacts EvaluateWorldContacts(Vector3 currentFeet)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentFeet);

        if (!IsActive || Kind == VaultKind.None)
            return default;

        var t = Math.Clamp(Progress, 0f, 1f);
        var fwdX = -MathF.Sin(HeadingYaw);
        var fwdZ = -MathF.Cos(HeadingYaw);
        // Right vector for +Y up and forward = (fwdX, 0, fwdZ) is (-fwdZ, 0, fwdX).
        var right = new Vector3(-fwdZ, 0f, fwdX);

        var lipCenter = new Vector3(_topEdgeXZ.X, TopY + 0.03f, _topEdgeXZ.Y);
        var leftHandWorld = lipCenter - right * 0.24f;
        var rightHandWorld = lipCenter + right * 0.24f;

        float leftHandWeight;
        float rightHandWeight;
        float footWeight;
        float leftFootMinY;
        float rightFootMinY;
        var crestSupportWeight = 0f;

        if (Kind == VaultKind.Vault)
        {
            leftHandWeight = SmoothBand(t, 0.05f, 0.20f, 0.70f, 0.88f);
            rightHandWeight = SmoothBand(t, 0.08f, 0.23f, 0.72f, 0.90f);
            footWeight = SmoothBand(t, 0.12f, 0.30f, 0.72f, 0.92f);
            leftFootMinY = MathF.Max(currentFeet.Y + 0.04f, TopY + 0.10f);
            rightFootMinY = MathF.Max(currentFeet.Y + 0.04f, TopY + 0.07f);
        }
        else if (ObstacleHeight > 1.35f)
        {
            leftHandWeight = DropsToFarSide
                ? SmoothBand(t, 0.10f, 0.20f, 0.51f, 0.61f)
                : SmoothBand(t, 0.10f, 0.22f, 0.58f, 0.74f);
            rightHandWeight = DropsToFarSide
                ? SmoothBand(t, 0.12f, 0.23f, 0.56f, 0.68f)
                : SmoothBand(t, 0.12f, 0.24f, 0.64f, 0.78f);
            footWeight = DropsToFarSide
                ? SmoothBand(t, 0.45f, 0.61f, 0.67f, MantleDropStart)
                : SmoothBand(t, 0.45f, 0.62f, 0.82f, 0.96f);
            var minCrestY = DropsToFarSide ? TopY + 0.06f : End.Y + 0.04f;
            leftFootMinY = MathF.Max(currentFeet.Y + 0.03f, minCrestY);
            rightFootMinY = MathF.Max(currentFeet.Y + 0.03f, minCrestY);
            crestSupportWeight = DropsToFarSide
                ? SmoothBand(t, 0.53f, 0.60f, 0.68f, MantleDropStart)
                : SmoothBand(t, 0.60f, 0.72f, 0.96f, 1f);
        }
        else
        {
            leftHandWeight = SmoothBand(t, 0.06f, 0.20f, 0.68f, 0.86f);
            rightHandWeight = SmoothBand(t, 0.08f, 0.22f, 0.70f, 0.88f);
            footWeight = SmoothBand(t, 0.35f, 0.55f, 0.80f, 0.95f);
            leftFootMinY = MathF.Max(currentFeet.Y + 0.03f, TopY + 0.06f);
            rightFootMinY = MathF.Max(currentFeet.Y + 0.03f, TopY + 0.05f);
        }

        return new VaultWorldContacts(
            leftHandWeight > 1e-4f,
            leftHandWorld,
            leftHandWeight,
            rightHandWeight > 1e-4f,
            rightHandWorld,
            rightHandWeight,
            footWeight > 1e-4f,
            leftFootMinY,
            rightFootMinY,
            footWeight,
            crestSupportWeight,
            TopY);
    }

    /// <summary>Finds support under an animated foot on the obstacle's crest.</summary>
    public static bool TryFindCrestSupport(IRaycastSource world, Vector3 foot, float crestY, out PhysicsRayHit hit)
    {
        ArgumentNullException.ThrowIfNull(world);
        const float topTolerance = 0.12f;
        var origin = new Vector3(foot.X, crestY + topTolerance, foot.Z);
        return world.Raycast(origin, -Vector3.UnitY, 2f * topTolerance, CollisionLayer.WorldStatic, out hit) &&
               hit.Normal.Y >= MinTopSurfaceNormalY;
    }

    private static float SmoothBand(float t, float inStart, float inEnd, float outStart, float outEnd)
    {
        if (t <= inStart || t >= outEnd)
            return 0f;
        if (t < inEnd)
            return SmoothStep01((t - inStart) / MathF.Max(1e-4f, inEnd - inStart));
        if (t > outStart)
            return 1f - SmoothStep01((t - outStart) / MathF.Max(1e-4f, outEnd - outStart));
        return 1f;
    }

    private void Begin(
        VaultKind kind,
        Vector3 start,
        Vector3 apex,
        Vector3 end,
        float durationSeconds,
        Vector2 headingDir,
        float obstacleHeight,
        float topY,
        bool dropsToFarSide,
        Vector2 wallFaceXZ,
        Vector2 topEdgeXZ)
    {
        IsActive = true;
        Kind = kind;
        Progress = 0f;
        DurationSeconds = durationSeconds;
        Start = start;
        Apex = apex;
        End = end;
        HeadingYaw = MathF.Atan2(-headingDir.X, -headingDir.Y);
        ObstacleHeight = obstacleHeight;
        TopY = topY;
        DropsToFarSide = dropsToFarSide;
        _wallFaceXZ = wallFaceXZ;
        _topEdgeXZ = topEdgeXZ;
    }

    private Vector3 EvaluateMantlePosition(float t)
    {
        var startXZ = new Vector2(Start.X, Start.Z);
        var endXZ = new Vector2(End.X, End.Z);

        var crestY = Apex.Y;
        var tall = ObstacleHeight > 1.35f;
        var riseEnd = DropsToFarSide ? 0.57f : 0.72f;
        if (t < riseEnd)
        {
            var approachEnd = tall ? (DropsToFarSide ? 0.18f : 0.22f) : 0.22f;
            var pullStart = tall ? (DropsToFarSide ? 0.30f : 0.36f) : approachEnd;
            var hangY = tall ? MathF.Max(Start.Y + 0.12f, TopY - 2.05f) : Start.Y;
            if (t <= approachEnd)
            {
                var u = t / approachEnd;
                var xz = Vector2.Lerp(startXZ, _wallFaceXZ, SmoothStep01(u));
                var y = Start.Y + (hangY - Start.Y) * (1f - (1f - u) * (1f - u));
                return new Vector3(xz.X, y, xz.Y);
            }

            // Keep the capsule outside the wall until its bottom clears the top.
            var pull = SmoothStep01((t - pullStart) / (riseEnd - pullStart));
            return new Vector3(_wallFaceXZ.X, hangY + (crestY - hangY) * pull, _wallFaceXZ.Y);
        }

        if (!DropsToFarSide)
        {
            var u = SmoothStep01((t - riseEnd) / (1f - riseEnd));
            var xz = Vector2.Lerp(_wallFaceXZ, endXZ, u);
            return new Vector3(xz.X, crestY + (End.Y - crestY) * u, xz.Y);
        }

        if (t <= MantleDropStart)
        {
            var u = SmoothStep01((t - riseEnd) / (MantleDropStart - riseEnd));
            var xz = Vector2.Lerp(_wallFaceXZ, _farClearXZ, u);
            return new Vector3(xz.X, crestY, xz.Y);
        }

        var drop = (t - MantleDropStart) / (1f - MantleDropStart);
        var landingXZ = Vector2.Lerp(_farClearXZ, endXZ, SmoothStep01(drop));
        return new Vector3(landingXZ.X, crestY + (End.Y - crestY) * drop * drop, landingXZ.Y);
    }

    private static Vector2 FindFarLip(IRaycastSource physics, Vector2 onTop, Vector2 beyond, float topY)
    {
        // The probes already found a drop beyond the top. Locate its edge before moving the capsule down.
        for (var i = 0; i < 7; i++)
        {
            var middle = Vector2.Lerp(onTop, beyond, 0.5f);
            if (physics.Raycast(new Vector3(middle.X, topY + 0.25f, middle.Y), -Vector3.UnitY,
                    0.35f, CollisionLayer.WorldStatic, out var hit) && hit.Normal.Y >= MinTopSurfaceNormalY)
                onTop = middle;
            else
                beyond = middle;
        }
        return beyond;
    }

    private static float SmoothStep01(float x)
    {
        var t = Math.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static bool TryProbeObstacleFront(
        IRaycastSource physics, Vector3 feet, Vector3 fwd3, float maxDistance, out PhysicsRayHit hit)
    {
        if (physics.Raycast(new Vector3(feet.X, feet.Y + 1.15f, feet.Z), fwd3,
                maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY)
            return true;

        if (physics.Raycast(new Vector3(feet.X, feet.Y + 0.55f, feet.Z), fwd3,
                maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY)
            return true;

        return physics.Raycast(new Vector3(feet.X, feet.Y + 0.39f, feet.Z), fwd3,
                   maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY;
    }

    private static bool TryFindObstacleTop(
        IRaycastSource physics, Vector3 feet, Vector2 fwdXZ, Vector3 fwd3, float maxForwardDist, Vector3 frontHitPos,
        out PhysicsRayHit topHit, out Vector2 topProbeXZ)
    {
        // Probe medium/low ledges from 1.90 m first so low ceilings above climbable ledges still trigger headroom rejection.
        var lowProbeY = feet.Y + 1.90f;
        if (TryProbeTopAtHeight(physics, feet.Y, lowProbeY, 1.75f, fwdXZ, frontHitPos, 0.35f, out topHit, out topProbeXZ) ||
            TryProbeTopAtHeight(physics, feet.Y, lowProbeY, 1.75f, fwdXZ, frontHitPos, 0.08f, out topHit, out topProbeXZ))
        {
            return true;
        }

        // Fall back to tall continuous walls (up to MaxObstacleHeightMeters, e.g. 2.7 m compound walls).
        var highProbeY = feet.Y + MaxObstacleHeightMeters + 0.35f;
        var highRayLength = MaxObstacleHeightMeters + 0.25f;
        if (!(TryProbeTopAtHeight(physics, feet.Y, highProbeY, highRayLength, fwdXZ, frontHitPos, 0.28f, out topHit, out topProbeXZ) ||
              TryProbeTopAtHeight(physics, feet.Y, highProbeY, highRayLength, fwdXZ, frontHitPos, 0.08f, out topHit, out topProbeXZ)))
            return false;

        // Require a solid vertical wall face beneath the upper surface so an overhang/ceiling above an open gap is never mistaken for a tall wall.
        var topY = topHit.Position.Y;
        return physics.Raycast(new Vector3(feet.X, feet.Y + 1.70f, feet.Z), fwd3,
                   maxForwardDist, CollisionLayer.WorldStatic, out var midHit) &&
               midHit.Normal.Y < MaxWallFaceNormalY &&
               physics.Raycast(new Vector3(feet.X, topY - 0.30f, feet.Z), fwd3,
                   maxForwardDist, CollisionLayer.WorldStatic, out var upperHit) &&
               upperHit.Normal.Y < MaxWallFaceNormalY;
    }

    private static bool TryProbeTopAtHeight(
        IRaycastSource physics, float feetY, float probeY, float rayLength,
        Vector2 fwdXZ, Vector3 frontHitPos, float insetMeters,
        out PhysicsRayHit topHit, out Vector2 topProbeXZ)
    {
        topProbeXZ = new Vector2(frontHitPos.X, frontHitPos.Z) + fwdXZ * insetMeters;
        return physics.Raycast(new Vector3(topProbeXZ.X, probeY, topProbeXZ.Y), -Vector3.UnitY,
                   rayLength, CollisionLayer.WorldStatic, out topHit) &&
               topHit.Position.Y < probeY - 0.02f &&
               topHit.Normal.Y >= MinTopSurfaceNormalY &&
               topHit.Position.Y - feetY >= MinObstacleHeightMeters;
    }

    private static bool TryFindVaultLanding(
        IRaycastSource physics, Vector3 feet, Vector2 fwdXZ, Vector3 fwd3, Vector3 frontHitPos, float topY,
        float requiredClearance, out float landingGroundY, out Vector2 landingXZ)
    {
        landingGroundY = 0f;
        landingXZ = default;

        Span<float> distances = [1.15f, 1.50f];
        for (var i = 0; i < distances.Length; i++)
        {
            var dist = distances[i];
            var candidateXZ = new Vector2(frontHitPos.X, frontHitPos.Z) + fwdXZ * dist;
            var sweepStart = new Vector3(frontHitPos.X - fwdXZ.X * 0.10f, topY + 0.35f, frontHitPos.Z - fwdXZ.Y * 0.10f);
            if (physics.Raycast(sweepStart, fwd3, dist + 0.25f, CollisionLayer.WorldStatic, out _))
                continue;

            var downRayLength = topY - feet.Y + 1.85f;
            if (!physics.Raycast(new Vector3(candidateXZ.X, topY + 0.50f, candidateXZ.Y), -Vector3.UnitY,
                    downRayLength, CollisionLayer.WorldStatic, out var farHit))
                continue;

            if (farHit.Normal.Y < MinTopSurfaceNormalY ||
                farHit.Position.Y > topY - 0.20f ||
                MathF.Abs(farHit.Position.Y - feet.Y) > 1.60f)
                continue;

            if (requiredClearance > 0f)
            {
                var nearLanding = candidateXZ - fwdXZ * requiredClearance;
                if (physics.Raycast(new Vector3(nearLanding.X, topY + 0.25f, nearLanding.Y), -Vector3.UnitY,
                        0.35f, CollisionLayer.WorldStatic, out _))
                    continue;
            }

            landingGroundY = farHit.Position.Y;
            landingXZ = candidateXZ;
            return true;
        }

        return false;
    }
}
