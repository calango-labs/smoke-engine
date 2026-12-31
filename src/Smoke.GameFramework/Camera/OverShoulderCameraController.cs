using Smoke.Extensions;
using Smoke.Mathematics;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>
/// Over-the-shoulder camera for third-person shooters. Blends distance, shoulder offset, field of view and look
/// sensitivity between exploring and aiming, swaps shoulders, and keeps the eye in front of world geometry.
/// </summary>
/// <remarks>
/// Call <see cref="Update"/> once per step. <see cref="Pose"/> and <see cref="GetCamera"/> only read the result, so any
/// number of consumers see the same view. Changing <see cref="ThirdPersonCameraBase.Yaw"/> and other settings takes
/// effect on the next update.
/// </remarks>
public class OverShoulderCameraController : ThirdPersonCameraBase
{
    // Sweeps stop this far short of contact: a boom starting exactly against a wall counts as already blocked.
    private const float ContactSkin = 0.01f;

    private ShoulderSwapController _shoulder;
    private CameraPose _pose;
    private float _aimProgress;
    private float _rightReach;
    private float _leftReach;
    private float _boomReach;
    private float _lateral;
    // False until the first update after creation or Reset, which skips easing.
    private bool _primed;
    private bool _hasPose;

    /// <summary>Creates a camera 3.2 units behind the right shoulder, looking slightly down.</summary>
    public OverShoulderCameraController() => Pitch = -0.1f;

    /// <summary>Whether the player is aiming. The view blends toward the aim settings over <see cref="AimTransitionSeconds"/>.</summary>
    public bool Aiming { get; set; }
    /// <summary>Eased aim weight from 0 (exploring) to 1 (aiming).</summary>
    public float AimBlend => _aimProgress * _aimProgress * (3f - 2f * _aimProgress);
    /// <summary>Whether the camera is on, or moving to, the left shoulder.</summary>
    public bool IsLeftShoulder => _shoulder.IsLeftShoulder;

    /// <summary>Seconds for a full transition between exploring and aiming. Zero switches on the next update.</summary>
    public float AimTransitionSeconds
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value); field = value; }
    } = 0.2f;

    /// <summary>Sideways distance from the pivot while exploring.</summary>
    public float ShoulderOffset
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value); field = value; }
    } = 0.45f;

    /// <summary>Sideways distance from the pivot while aiming.</summary>
    public float AimShoulderOffset
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value); field = value; }
    } = 0.6f;

    /// <summary>Distance behind the pivot while aiming. <see cref="ThirdPersonCameraBase.Distance"/> applies while exploring.</summary>
    public float AimDistance
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value); field = value; }
    } = 1.5f;

    /// <summary>Vertical field of view in radians while aiming.</summary>
    public float AimVerticalFovRadians
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value); field = value; }
    } = MathF.PI * 2f / 9f;

    /// <summary>Multiplier for look input while fully aiming.</summary>
    public float AimSensitivityScale
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value); field = value; }
    } = 0.5f;

    /// <summary>Rate of the shoulder swap blend. Higher values are faster.</summary>
    public float ShoulderSwapSharpness
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value); field = value; }
    } = 12f;

    /// <summary>Radius kept clear around the camera. Keep it larger than the distance to the near plane corners.</summary>
    public float CollisionRadius
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value); field = value; }
    } = 0.2f;

    /// <summary>Rate at which the camera eases back out after an obstruction. Pulling in is immediate.</summary>
    public float CollisionRecoverySharpness
    {
        get;
        set { ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value); field = value; }
    } = 8f;

    /// <summary>Layers that block the camera.</summary>
    public CollisionLayer CollisionMask { get; set; } = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

    /// <summary>The pose computed by the last <see cref="Update"/>, also after <see cref="Reset"/>. Before the first update, the unobstructed pose at the world origin.</summary>
    public CameraPose Pose => _hasPose ? _pose : ComputePose(Vector3.Zero);

    /// <summary>Moves the view to the other shoulder.</summary>
    public void SwapShoulder() => _shoulder.Toggle();

    /// <summary>Returns to exploring on the right shoulder. <see cref="Pose"/> keeps the last view until the next update, which starts without easing, as after a teleport.</summary>
    public void Reset()
    {
        _shoulder.Reset();
        Aiming = false;
        _aimProgress = 0f;
        _rightReach = _leftReach = _boomReach = _lateral = 0f;
        _primed = false;
    }

    /// <summary>Advances the transitions and places the camera around <paramref name="anchorPosition"/> without allocating.</summary>
    /// <param name="deltaSeconds">Elapsed time in seconds.</param>
    /// <param name="anchorPosition">The character position given to <see cref="ThirdPersonCameraBase.ComputePivot"/>.
    /// Keep the resulting pivot farther than <see cref="CollisionRadius"/> from geometry, or the camera closes in on it.</param>
    /// <param name="collision">World that blocks the camera, or null to skip collision.</param>
    public void Update(float deltaSeconds, Vector3 anchorPosition, ICollisionQueries? collision = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(anchorPosition);

        var step = AimTransitionSeconds > 0f ? deltaSeconds / AimTransitionSeconds : 1f;
        _aimProgress = Aiming ? MathF.Min(1f, _aimProgress + step) : MathF.Max(0f, _aimProgress - step);
        var side = _shoulder.Step(deltaSeconds, ShoulderSwapSharpness);

        // Probes always reach the longest offset and boom in use, so an unobstructed result never lags the aim blend.
        var pivot = ComputePivot(anchorPosition);
        var right = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromYawPitchRoll(Yaw, Pitch, 0f));
        var maxOffset = MathF.Max(ShoulderOffset, AimShoulderOffset);
        _rightReach = Ease(_rightReach, Clearance(collision, pivot, right * maxOffset), deltaSeconds);
        _leftReach = Ease(_leftReach, Clearance(collision, pivot, -right * maxOffset), deltaSeconds);
        _lateral = Math.Clamp(side * float.Lerp(ShoulderOffset, AimShoulderOffset, AimBlend), -_leftReach, _rightReach);

        var boom = -ComputeOrbitForward(Yaw, Pitch) * MathF.Max(Distance, AimDistance);
        _boomReach = Ease(_boomReach, Clearance(collision, pivot + right * _lateral, boom), deltaSeconds);

        _primed = true;
        _pose = ComputePose(anchorPosition);
        _hasPose = true;
    }

    /// <summary>The camera for <see cref="Pose"/>, with near and far planes at 0.1 and 500 units.</summary>
    public Camera3D GetCamera()
    {
        var pose = Pose;
        return new Camera3D(pose.Position, pose.Target, Vector3.UnitY, pose.VerticalFovRadians, .1f, 500);
    }

    protected override Vector3 ComputeLocalOffset() =>
        new(_primed ? _lateral : float.Lerp(ShoulderOffset, AimShoulderOffset, AimBlend) * _shoulder.CurrentSide, 0f, 0f);

    protected override float ComputeDesiredDistance() => float.Lerp(Distance, AimDistance, AimBlend);

    protected override float ComputeVerticalFovRadians() =>
        float.Lerp(DefaultVerticalFovRadians, AimVerticalFovRadians, AimBlend);

    protected override float ComputeLookSensitivityScale() => float.Lerp(1f, AimSensitivityScale, AimBlend);

    protected override float ResolveCollisionDistance(Vector3 pivot, Vector3 desiredEye, float desiredDistance) =>
        _primed ? MathF.Min(_boomReach, desiredDistance) : desiredDistance;

    private float Ease(float reach, float clear, float deltaSeconds) =>
        _primed ? UpdateBoomReach(reach, clear, CollisionRecoverySharpness, deltaSeconds) : clear;

    private float Clearance(ICollisionQueries? collision, Vector3 origin, Vector3 displacement)
    {
        var length = displacement.Length();
        if (collision is null || length <= 0f)
            return length;
        return collision.SweepSphere(origin, CollisionRadius, displacement, CollisionMask, ignoredBody: null, out var fraction)
            ? MathF.Max(0f, length * fraction - ContactSkin)
            : length;
    }
}
