using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>The point under the crosshair and the direction from the muzzle that reaches it.</summary>
/// <param name="AimPoint">First surface on the crosshair ray, or the far end of the weapon range.</param>
/// <param name="Direction">Unit direction from the muzzle toward <paramref name="AimPoint"/>.</param>
/// <param name="AimHit">True when the crosshair ray hit a surface within range.</param>
public readonly record struct ConvergedAim(Vector3 AimPoint, Vector3 Direction, bool AimHit);

/// <summary>
/// Converges an over-the-shoulder shot on the crosshair. The camera sits beside and behind the weapon, so firing
/// from the muzzle along the camera direction travels parallel to the crosshair ray and misses the point under it
/// by the shoulder offset at every range. Following the common third-person pattern (Unreal's ShooterGame
/// <c>GetCameraDamageStartLocation</c> and Lyra's <c>CameraTowardsFocus</c> targeting), the crosshair ray starts at
/// the shooter's depth along the camera direction, so nothing between the camera and the shooter is targeted, and
/// the shot then leaves the muzzle toward the point that ray finds. The bullet trace stays from the muzzle, so cover
/// in front of the weapon still stops it even when the camera sees past.
/// </summary>
public static class ThirdPersonAim
{
    /// <param name="cameraEye">Eye of the camera the player sees, after recoil kick, shake and collision.</param>
    /// <param name="cameraForward">Direction through the screen centre of that camera.</param>
    /// <param name="muzzle">World position the shot leaves from.</param>
    /// <param name="rangeMeters">Weapon range; the crosshair ray extends this far past the shooter's depth.</param>
    public static ConvergedAim ConvergeOnCrosshair(
        Vector3 cameraEye,
        Vector3 cameraForward,
        Vector3 muzzle,
        float rangeMeters,
        IRaycastSource physicsWorld,
        CharacterController? shooter,
        CollisionLayer raycastMask,
        float minConvergenceMeters)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        var lengthSquared = cameraForward.LengthSquared();
        if (lengthSquared < 1e-8f || rangeMeters <= 0f)
            return new ConvergedAim(muzzle, cameraForward, AimHit: false);

        var forward = cameraForward / MathF.Sqrt(lengthSquared);
        var shooterDepth = MathF.Max(0f, Vector3.Dot(muzzle - cameraEye, forward));
        var traceStart = cameraEye + forward * shooterDepth;
        var aimHit = physicsWorld.Raycast(traceStart, forward, rangeMeters, raycastMask, shooter, out var hit);
        var aimPoint = aimHit ? hit.Position : traceStart + forward * rangeMeters;

        var toAim = aimPoint - muzzle;
        var direction = Vector3.Dot(toAim, forward) > minConvergenceMeters ? Vector3.Normalize(toAim) : forward;
        return new ConvergedAim(aimPoint, direction, aimHit);
    }
}
