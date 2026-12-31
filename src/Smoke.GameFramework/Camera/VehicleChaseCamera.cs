using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Camera;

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

    // ChaseCameraSettings' defaults were tuned with a side-view model of the chase rig checked against in-game
    // measurements: the vehicle stays in the lower third of the screen (about -0.48 at rest, -0.50 at full framing speed,
    // in NDC) while the road hidden behind the roof shrinks from 5.5 m to 4.9 m. The look-ahead stays short because it
    // moves the whole boom forward; a long one pushes the vehicle out of the bottom of the frame, so speed mostly
    // lengthens the boom.

    /// <param name="anchor">Drawn vehicle position.</param>
    /// <param name="cameraForward">Camera look direction; only its heading in the ground plane places the look-ahead.</param>
    /// <param name="speedMetersPerSecond">Vehicle speed, already smoothed by the caller to avoid jitter.</param>
    /// <param name="settings">Tuning; null uses <see cref="ChaseCameraSettings.Default"/>.</param>
    /// <param name="up">
    /// Unit normal of the ground plane, for loops and banked tracks (for example <c>CourseSample.Up</c>); null is world up.
    /// </param>
    public static ChaseCameraFraming Frame(Vector3 anchor, Vector3 cameraForward, float speedMetersPerSecond,
        ChaseCameraSettings? settings = null, Vector3? up = null)
    {
        var tuning = settings ?? new ChaseCameraSettings();
        var t = float.IsFinite(speedMetersPerSecond)
            ? Math.Clamp(MathF.Abs(speedMetersPerSecond) / tuning.FullFramingSpeedMetersPerSecond, 0f, 1f)
            : 0f;
        var eased = t * t * (3f - 2f * t);

        var groundUp = up ?? Vector3.UnitY;
        var heading = up is null
            ? new Vector3(cameraForward.X, 0f, cameraForward.Z)
            : cameraForward - groundUp * Vector3.Dot(cameraForward, groundUp);
        var headingLength = heading.Length();
        heading = headingLength > 1e-5f ? heading / headingLength : -Vector3.UnitZ;

        var lookAhead = tuning.RestLookAheadMeters + (tuning.FastLookAheadMeters - tuning.RestLookAheadMeters) * eased;
        var pivot = anchor + groundUp * tuning.PivotHeightMeters + heading * lookAhead;
        var distance = tuning.RestDistanceMeters + (tuning.FastDistanceMeters - tuning.RestDistanceMeters) * eased;
        return new ChaseCameraFraming(pivot, distance, tuning.BaseVerticalFovRadians + tuning.FastFovGainRadians * eased);
    }

    /// <summary>
    /// Builds the chase camera for a framing on a tilted or inverted road: the eye trails <paramref name="forward"/>
    /// (projected onto the plane of <paramref name="up"/>) at <paramref name="pitchRadians"/> above that plane.
    /// On level ground with world up, <see cref="Camera3D.CreateOrbit"/> is equivalent.
    /// </summary>
    public static Camera3D CreateCamera(in ChaseCameraFraming framing, Vector3 forward, Vector3 up,
        float pitchRadians = DefaultPitchRadians, float nearPlane = 0.1f, float farPlane = 500f)
    {
        var heading = forward - up * Vector3.Dot(forward, up);
        var length = heading.Length();
        // A forward parallel to up has no heading; any direction in the plane keeps the camera defined.
        if (length <= 1e-5f)
        {
            heading = Vector3.Cross(up, MathF.Abs(up.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ);
            length = heading.Length();
        }

        var (sine, cosine) = MathF.SinCos(pitchRadians);
        var eye = framing.Pivot - (heading / length * cosine - up * sine) * framing.Distance;
        return new Camera3D(eye, framing.Pivot, up, framing.VerticalFovRadians, nearPlane, farPlane);
    }

    /// <summary>Reverse speed above which a sustained reverse turns the camera toward the direction of travel.</summary>
    public const float ReverseFollowSpeedMetersPerSecond = 2f;

    /// <summary>How long the reverse must last before the camera turns, so a short shunt does not swing it.</summary>
    public const float ReverseFollowDelaySeconds = 0.5f;

    /// <summary>Forward speed that hands the camera back to the bonnet view after a reverse.</summary>
    public const float ForwardResumeSpeedMetersPerSecond = 0.8f;

    /// <summary>
    /// Chooses where the chase camera swings. Moving forward it trails the vehicle as before. A sustained reverse turns
    /// it to look along the direction of travel, behind the vehicle, so the driver sees where the vehicle goes; it keeps
    /// that view while the vehicle stops between manoeuvres and returns over the bonnet once the vehicle drives forward.
    /// </summary>
    /// <param name="vehicleYaw">Heading of the vehicle's nose (radians).</param>
    /// <param name="forwardSpeedMetersPerSecond">Signed speed along the nose; negative while reversing.</param>
    /// <param name="settings">Tuning; null uses <see cref="ChaseCameraSettings.Default"/>.</param>
    public static ChaseFollowTarget ResolveFollow(float vehicleYaw, float forwardSpeedMetersPerSecond, float deltaSeconds,
        ref ChaseFollowState state, ChaseCameraSettings? settings = null)
    {
        var tuning = settings ?? new ChaseCameraSettings();
        if (!float.IsFinite(forwardSpeedMetersPerSecond) || !float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            return new ChaseFollowTarget(false, vehicleYaw, tuning.ForwardSmoothSeconds);

        if (forwardSpeedMetersPerSecond < -tuning.ReverseFollowSpeedMetersPerSecond)
        {
            state.ReverseSeconds += deltaSeconds;
            if (state.ReverseSeconds >= tuning.ReverseFollowDelaySeconds)
                state.WatchingReverse = true;
        }
        else
        {
            state.ReverseSeconds = 0f;
            if (forwardSpeedMetersPerSecond > tuning.ForwardResumeSpeedMetersPerSecond)
                state.WatchingReverse = false;
        }

        if (state.WatchingReverse)
        {
            var reverseYaw = vehicleYaw + MathF.PI;
            return new ChaseFollowTarget(forwardSpeedMetersPerSecond < -tuning.ForwardResumeSpeedMetersPerSecond, reverseYaw,
                tuning.ReverseSmoothSeconds);
        }

        return new ChaseFollowTarget(forwardSpeedMetersPerSecond > tuning.ForwardFollowSpeedMetersPerSecond, vehicleYaw,
            tuning.ForwardSmoothSeconds);
    }

    public static float ClampPitch(float pitchRadians) =>
        float.IsFinite(pitchRadians) ? Math.Clamp(pitchRadians, MinPitchRadians, MaxPitchRadians) : DefaultPitchRadians;
}
