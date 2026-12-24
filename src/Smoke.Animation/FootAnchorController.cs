using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Diagnostic reason why a planted foot anchor was released.</summary>
public enum FootAnchorReleaseReason : byte
{
    None = 0,
    ContactEnded = 1,
    Airborne = 2,
    Teleport = 3,
    Unreachable = 4,
    Pivot = 5
}

/// <summary>World-space support sample under one foot, including optional moving-support velocity.</summary>
public readonly record struct FootSupportSample(
    bool HasGround,
    Vector3 GroundPointWorld,
    Vector3 GroundNormalWorld,
    Vector3 SupportVelocityWorld = default,
    float SupportYawDeltaRadians = 0f);

/// <summary>Per-step inputs to <see cref="FootAnchorController.Step"/>.</summary>
public readonly record struct FootAnchorInput(
    bool IsGrounded,
    bool ResetRequested,
    Vector3 CharacterFeetWorld,
    Quaternion CharacterRotation,
    float DeltaSeconds,
    float LeftContactWeight,
    float RightContactWeight,
    FootContactRegion LeftRegion,
    FootContactRegion RightRegion,
    FootSupportSample LeftSupport,
    FootSupportSample RightSupport);

/// <summary>Resolved leg IK targets and anchor states produced by <see cref="FootAnchorController.Step"/>.</summary>
public readonly record struct FootAnchorResult(
    FootIkGroundTarget LeftTarget,
    FootIkGroundTarget RightTarget,
    FootAnchorReleaseReason LeftRelease,
    FootAnchorReleaseReason RightRelease,
    bool LeftAnchored,
    bool RightAnchored);

/// <summary>
/// Allocation-free bipedal foot anchor state machine that pins planted feet to world or moving supports,
/// blends out smoothly on contact exit, and releases cleanly on airborne, teleport, pivot, or unreachable drift.
/// </summary>
public sealed class FootAnchorController
{
    public const float DefaultMaxHorizontalReachMeters = 0.22f;
    public const float DefaultTeleportDistanceMeters = 1.0f;
    public const float DefaultMaxPivotYawDeltaRadians = 0.65f;
    public const float DefaultReleaseBlendSeconds = 0.10f;
    public const float DefaultAnchorEngageThreshold = 0.5f;

    private struct FootState
    {
        public bool Anchored;
        public Vector3 AnchorWorld;
        public float BlendWeight;
        public float AnchorStartYaw;
        public FootAnchorReleaseReason LastRelease;
    }

    private FootState _left;
    private FootState _right;
    private Vector3 _lastCharacterFeet;
    private float _lastCharacterYaw;
    private bool _hasPreviousFrame;

    public float MaxHorizontalReachMeters { get; init; } = DefaultMaxHorizontalReachMeters;
    public float TeleportDistanceMeters { get; init; } = DefaultTeleportDistanceMeters;
    public float MaxPivotYawDeltaRadians { get; init; } = DefaultMaxPivotYawDeltaRadians;
    public float ReleaseBlendSeconds { get; init; } = DefaultReleaseBlendSeconds;
    public float AnchorEngageThreshold { get; init; } = DefaultAnchorEngageThreshold;

    public void Reset()
    {
        _left = new FootState { LastRelease = FootAnchorReleaseReason.Teleport };
        _right = new FootState { LastRelease = FootAnchorReleaseReason.Teleport };
        _lastCharacterFeet = Vector3.Zero;
        _lastCharacterYaw = 0f;
        _hasPreviousFrame = false;
    }

    public FootAnchorResult Step(
        in FootAnchorInput input,
        Vector3 leftFootModelPos,
        Vector3 rightFootModelPos,
        float leftSoleRestY,
        float rightSoleRestY)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(input.CharacterFeetWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinite(input.DeltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(leftFootModelPos);
        ArgumentOutOfRangeException.ThrowIfNotFinite(rightFootModelPos);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(leftSoleRestY);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rightSoleRestY);

        var dt = MathF.Max(0f, input.DeltaSeconds);
        var charRot = Quaternion.Normalize(input.CharacterRotation);
        var invRot = Quaternion.Conjugate(charRot);
        var yaw = ExtractYaw(charRot);

        var teleported = input.ResetRequested ||
            (_hasPreviousFrame &&
             Vector3.DistanceSquared(input.CharacterFeetWorld, _lastCharacterFeet) >
             TeleportDistanceMeters * TeleportDistanceMeters);

        var frameYawDelta = _hasPreviousFrame ? MathF.Abs(WrapAngle(yaw - _lastCharacterYaw)) : 0f;

        if (teleported)
        {
            ReleaseImmediate(ref _left, FootAnchorReleaseReason.Teleport);
            ReleaseImmediate(ref _right, FootAnchorReleaseReason.Teleport);
        }
        else if (!input.IsGrounded)
        {
            ReleaseImmediate(ref _left, FootAnchorReleaseReason.Airborne);
            ReleaseImmediate(ref _right, FootAnchorReleaseReason.Airborne);
        }

        var leftTarget = StepFoot(ref _left, in input, input.LeftContactWeight, input.LeftRegion, input.LeftSupport,
            leftFootModelPos, leftSoleRestY, charRot, invRot, yaw, frameYawDelta, dt, teleported);
        var rightTarget = StepFoot(ref _right, in input, input.RightContactWeight, input.RightRegion, input.RightSupport,
            rightFootModelPos, rightSoleRestY, charRot, invRot, yaw, frameYawDelta, dt, teleported);

        _lastCharacterFeet = input.CharacterFeetWorld;
        _lastCharacterYaw = yaw;
        _hasPreviousFrame = true;

        return new FootAnchorResult(
            leftTarget,
            rightTarget,
            _left.LastRelease,
            _right.LastRelease,
            _left.Anchored,
            _right.Anchored);
    }

    private FootIkGroundTarget StepFoot(
        ref FootState state,
        in FootAnchorInput input,
        float contactWeight,
        FootContactRegion region,
        FootSupportSample support,
        Vector3 footModelPos,
        float soleRestY,
        Quaternion charRot,
        Quaternion invRot,
        float yaw,
        float frameYawDelta,
        float dt,
        bool teleported)
    {
        if (!teleported && input.IsGrounded)
        {
            if (!support.HasGround)
            {
                if (state.Anchored || state.BlendWeight > 0f)
                    ReleaseImmediate(ref state, FootAnchorReleaseReason.Airborne);
            }
            else if (state.Anchored)
            {
                if (contactWeight < AnchorEngageThreshold)
                {
                    state.Anchored = false;
                    state.LastRelease = FootAnchorReleaseReason.ContactEnded;
                    DecayBlend(ref state, dt);
                }
                else
                {
                    if (MathF.Abs(support.SupportYawDeltaRadians) > 1e-6f)
                    {
                        var rel = state.AnchorWorld - input.CharacterFeetWorld;
                        rel = Vector3.Transform(rel, Quaternion.CreateFromAxisAngle(Vector3.UnitY, support.SupportYawDeltaRadians));
                        state.AnchorWorld = input.CharacterFeetWorld + rel;
                        state.AnchorStartYaw = WrapAngle(state.AnchorStartYaw + support.SupportYawDeltaRadians);
                    }

                    state.AnchorWorld += support.SupportVelocityWorld * dt;
                    state.AnchorWorld.Y = support.GroundPointWorld.Y;

                    var anchorModel = Vector3.Transform(state.AnchorWorld - input.CharacterFeetWorld, invRot);
                    var horizDist = Vector2.Distance(
                        new Vector2(anchorModel.X, anchorModel.Z),
                        new Vector2(footModelPos.X, footModelPos.Z));
                    var totalYawDelta = MathF.Abs(WrapAngle(yaw - state.AnchorStartYaw));

                    if (frameYawDelta > MaxPivotYawDeltaRadians || totalYawDelta > MaxPivotYawDeltaRadians)
                    {
                        ReleaseImmediate(ref state, FootAnchorReleaseReason.Pivot);
                    }
                    else if (horizDist > MaxHorizontalReachMeters)
                    {
                        ReleaseImmediate(ref state, FootAnchorReleaseReason.Unreachable);
                    }
                    else
                    {
                        state.BlendWeight = 1f;
                        state.LastRelease = FootAnchorReleaseReason.None;
                    }
                }
            }
            else
            {
                // A fading walk can still report sole contact after the blended pose has lifted into a run.
                // Test authored lift before terrain adjustment, so a descending step can still engage.
                var lifted = region == FootContactRegion.Sole &&
                    footModelPos.Y - soleRestY > FootContactTracker.DefaultExitHeightMm * 0.001f;
                if (!lifted && contactWeight >= AnchorEngageThreshold && frameYawDelta <= MaxPivotYawDeltaRadians)
                {
                    var footWorld = input.CharacterFeetWorld + Vector3.Transform(footModelPos, charRot);
                    footWorld.Y = support.GroundPointWorld.Y;
                    state.Anchored = true;
                    state.AnchorWorld = footWorld;
                    state.BlendWeight = 1f;
                    state.AnchorStartYaw = yaw;
                    state.LastRelease = FootAnchorReleaseReason.None;
                }
                else
                {
                    DecayBlend(ref state, dt);
                }
            }
        }

        if (!input.IsGrounded || !support.HasGround)
            return default;

        var groundYModel = support.GroundPointWorld.Y - input.CharacterFeetWorld.Y;
        var normalLenSq = support.GroundNormalWorld.LengthSquared();
        var normalWorld = normalLenSq > 1e-6f
            ? support.GroundNormalWorld / MathF.Sqrt(normalLenSq)
            : Vector3.UnitY;
        var normalModel = Vector3.Normalize(Vector3.Transform(normalWorld, invRot));

        Vector2? horizontal = null;
        if (state.BlendWeight > 1e-4f)
        {
            var anchorModel = Vector3.Transform(state.AnchorWorld - input.CharacterFeetWorld, invRot);
            var currentXZ = new Vector2(footModelPos.X, footModelPos.Z);
            var anchorXZ = new Vector2(anchorModel.X, anchorModel.Z);
            horizontal = Vector2.Lerp(currentXZ, anchorXZ, state.BlendWeight);
        }

        // Preserve authored swing lift when unanchored or rolling; hold sole height flush when planted on Sole.
        var swingLift = state.Anchored && region == FootContactRegion.Sole
            ? 0f
            : MathF.Max(0f, footModelPos.Y - soleRestY);

        return new FootIkGroundTarget(
            true,
            groundYModel,
            normalModel,
            soleRestY + swingLift,
            1f,
            horizontal);
    }

    private void DecayBlend(ref FootState state, float dt)
    {
        if (state.BlendWeight <= 0f)
            return;
        var step = ReleaseBlendSeconds > 1e-4f ? dt / ReleaseBlendSeconds : 1f;
        state.BlendWeight = MathF.Max(0f, state.BlendWeight - step);
    }

    private static void ReleaseImmediate(ref FootState state, FootAnchorReleaseReason reason)
    {
        state.Anchored = false;
        state.BlendWeight = 0f;
        state.LastRelease = reason;
    }

    private static float ExtractYaw(Quaternion q)
    {
        var forward = Vector3.Transform(-Vector3.UnitZ, q);
        return MathF.Atan2(-forward.X, -forward.Z);
    }

    private static float WrapAngle(float radians)
    {
        var wrapped = (radians + MathF.PI) % (2f * MathF.PI);
        if (wrapped < 0f)
            wrapped += 2f * MathF.PI;
        return wrapped - MathF.PI;
    }
}
