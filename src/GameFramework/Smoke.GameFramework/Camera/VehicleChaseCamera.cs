using System.Numerics;

namespace Smoke.GameFramework.Camera;

/// <summary>Where the driving camera orbits and how wide it sees for one frame.</summary>
/// <param name="Pivot">Point the camera orbits and looks through, above and ahead of the vehicle.</param>
/// <param name="Distance">Boom length from <paramref name="Pivot"/> back to the eye.</param>
/// <param name="VerticalFovRadians">Vertical field of view.</param>
public readonly record struct ChaseCameraFraming(Vector3 Pivot, float Distance, float VerticalFovRadians);

/// <summary>Per-vehicle memory of whether the chase camera has turned to watch a reverse.</summary>
public struct ChaseFollowState
{
    /// <summary>Seconds the vehicle has kept reversing above <see cref="VehicleChaseCamera.ReverseFollowSpeedMetersPerSecond"/>.</summary>
    public float ReverseSeconds;

    /// <summary>Whether the camera looks along the reverse (behind the vehicle) instead of over its bonnet.</summary>
    public bool WatchingReverse;
}

/// <summary>Where the chase camera should swing this frame.</summary>
/// <param name="Follow">Whether the camera swings at all; it holds still while the vehicle creeps or the player looks around.</param>
/// <param name="TargetYaw">Camera yaw to swing toward (radians).</param>
/// <param name="SmoothSeconds">Swing smoothing time.</param>
public readonly record struct ChaseFollowTarget(bool Follow, float TargetYaw, float SmoothSeconds);

/// <summary>
/// Third-person chase framing for driving, following the conventions of open-world driving games: the camera looks
/// at a point ahead of the vehicle rather than at the vehicle, so the vehicle sits in the lower part of the screen
/// and the road ahead stays visible; the look-ahead, boom length and field of view grow with speed to show more road
/// and convey speed; and driving keeps its own pitch range, which never looks up from road level and recentres
/// when the player stops steering the camera.
/// </summary>
public static class VehicleChaseCamera
{
    /// <summary>Pitch the camera settles to while driving (about 14 degrees down).</summary>
    public const float DefaultPitchRadians = 0.24f;

    /// <summary>The player can look down at the road or up to near level, never up from road level.</summary>
    public const float MinPitchRadians = 0.06f;
    public const float MaxPitchRadians = 0.62f;

    /// <summary>Seconds without camera input before the pitch drifts back to <see cref="DefaultPitchRadians"/>.</summary>
    public const float RecenterDelaySeconds = 1.2f;

    /// <summary>Speed at which the speed-dependent framing reaches its far setting.</summary>
    public const float FullFramingSpeedMetersPerSecond = 25f;

    /// <summary>Lowest eye height above the terrain, so the camera never scrapes the road.</summary>
    public const float MinEyeAboveTerrainMeters = 1.1f;

    public const float BaseVerticalFovRadians = 2f * 0.5449974f;

    // Tuned with a side-view model of the chase rig checked against in-game measurements: the vehicle stays in the
    // lower third of the screen (about -0.48 at rest, -0.50 at full framing speed, in NDC) while the road hidden
    // behind the roof shrinks from 5.5 m to 4.9 m. The look-ahead stays short because it moves the whole boom
    // forward; a long one pushes the vehicle out of the bottom of the frame, so speed mostly lengthens the boom.
    private const float PivotHeightMeters = 2.2f;
    private const float RestLookAheadMeters = 1.0f;
    private const float FastLookAheadMeters = 2.5f;
    private const float RestDistanceMeters = 7.0f;
    private const float FastDistanceMeters = 8.6f;
    private const float FastFovGainRadians = 0.10f;

    /// <param name="anchor">Drawn vehicle position.</param>
    /// <param name="cameraForward">Camera look direction; only its horizontal heading places the look-ahead.</param>
    /// <param name="speedMetersPerSecond">Vehicle speed, already smoothed by the caller to avoid jitter.</param>
    public static ChaseCameraFraming Frame(Vector3 anchor, Vector3 cameraForward, float speedMetersPerSecond)
    {
        var t = float.IsFinite(speedMetersPerSecond)
            ? Math.Clamp(MathF.Abs(speedMetersPerSecond) / FullFramingSpeedMetersPerSecond, 0f, 1f)
            : 0f;
        var eased = t * t * (3f - 2f * t);

        var heading = new Vector3(cameraForward.X, 0f, cameraForward.Z);
        var headingLength = heading.Length();
        heading = headingLength > 1e-5f ? heading / headingLength : -Vector3.UnitZ;

        var lookAhead = RestLookAheadMeters + (FastLookAheadMeters - RestLookAheadMeters) * eased;
        var pivot = anchor + Vector3.UnitY * PivotHeightMeters + heading * lookAhead;
        var distance = RestDistanceMeters + (FastDistanceMeters - RestDistanceMeters) * eased;
        return new ChaseCameraFraming(pivot, distance, BaseVerticalFovRadians + FastFovGainRadians * eased);
    }

    /// <summary>Reverse speed above which a sustained reverse turns the camera toward the direction of travel.</summary>
    public const float ReverseFollowSpeedMetersPerSecond = 2f;

    /// <summary>How long the reverse must last before the camera turns, so a short shunt does not swing it.</summary>
    public const float ReverseFollowDelaySeconds = 0.5f;

    /// <summary>Forward speed that hands the camera back to the bonnet view after a reverse.</summary>
    public const float ForwardResumeSpeedMetersPerSecond = 0.8f;

    private const float ForwardFollowSpeedMetersPerSecond = 1.2f;
    private const float ForwardSmoothSeconds = 0.35f;
    private const float ReverseSmoothSeconds = 0.55f;

    /// <summary>
    /// Chooses where the chase camera swings. Moving forward it trails the vehicle as before. A sustained reverse turns
    /// it to look along the direction of travel, behind the vehicle, so the driver sees where the vehicle goes; it keeps
    /// that view while the vehicle stops between manoeuvres and returns over the bonnet once the vehicle drives forward.
    /// </summary>
    /// <param name="vehicleYaw">Heading of the vehicle's nose (radians).</param>
    /// <param name="forwardSpeedMetersPerSecond">Signed speed along the nose; negative while reversing.</param>
    public static ChaseFollowTarget ResolveFollow(float vehicleYaw, float forwardSpeedMetersPerSecond, float deltaSeconds,
        ref ChaseFollowState state)
    {
        if (!float.IsFinite(forwardSpeedMetersPerSecond) || !float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            return new ChaseFollowTarget(false, vehicleYaw, ForwardSmoothSeconds);

        if (forwardSpeedMetersPerSecond < -ReverseFollowSpeedMetersPerSecond)
        {
            state.ReverseSeconds += deltaSeconds;
            if (state.ReverseSeconds >= ReverseFollowDelaySeconds)
                state.WatchingReverse = true;
        }
        else
        {
            state.ReverseSeconds = 0f;
            if (forwardSpeedMetersPerSecond > ForwardResumeSpeedMetersPerSecond)
                state.WatchingReverse = false;
        }

        if (state.WatchingReverse)
        {
            var reverseYaw = vehicleYaw + MathF.PI;
            return new ChaseFollowTarget(forwardSpeedMetersPerSecond < -ForwardResumeSpeedMetersPerSecond, reverseYaw,
                ReverseSmoothSeconds);
        }

        return new ChaseFollowTarget(forwardSpeedMetersPerSecond > ForwardFollowSpeedMetersPerSecond, vehicleYaw,
            ForwardSmoothSeconds);
    }

    public static float ClampPitch(float pitchRadians) =>
        float.IsFinite(pitchRadians) ? Math.Clamp(pitchRadians, MinPitchRadians, MaxPitchRadians) : DefaultPitchRadians;
}
