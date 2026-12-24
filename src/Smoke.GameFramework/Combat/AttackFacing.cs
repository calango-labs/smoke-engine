using Smoke.Extensions;
using Smoke.Mathematics;

namespace Smoke.Combat;

/// <summary>Queues an action until its facing aligns or its waiting period expires.</summary>
public struct AttackFacing
{
    private bool _attackPending;
    private float _pendingSeconds;
    private float _pendingStanceSeconds;

    /// <summary>Seconds of combat stance left.</summary>
    public float StanceSeconds { get; private set; }

    /// <summary>Whether the body faces the aim this step: aiming, in combat stance, or pivoting for an attack.</summary>
    public bool FacesAim { get; private set; }

    /// <summary>Whether an attack is waiting for the body to face the aim.</summary>
    public readonly bool IsAttackPending => _attackPending;

    /// <summary>Drops the stance and any pending attack, for example when the player enters a vehicle or a menu.</summary>
    public void Clear() => this = default;

    /// <summary>Advances one simulation step.</summary>
    /// <param name="heading">The player's current heading (radians).</param>
    /// <param name="aimYaw">The camera or aim yaw the attack is directed at.</param>
    /// <param name="aimHeld">Whether the aim input is held with a weapon that aims.</param>
    /// <param name="sprintHeld">Whether the sprint input is held; it ends the stance unless an attack is pending.</param>
    /// <param name="attackRequested">Whether an attack was requested this step.</param>
    /// <param name="stanceSeconds">Length of the stance after the action.</param>
    /// <param name="deltaSeconds">Step length.</param>
    /// <param name="turnSpeed">Maximum turn speed in radians per second.</param>
    /// <param name="tolerance">Allowed angular difference in radians.</param>
    /// <param name="maxDelay">Maximum time the pending action can wait.</param>
    /// <param name="attackNow">Set when the pending attack should fire this step.</param>
    /// <returns>The new heading while <see cref="FacesAim"/>; otherwise <paramref name="heading"/> unchanged.</returns>
    public float Step(float heading, float aimYaw, bool aimHeld, bool sprintHeld, bool attackRequested, float stanceSeconds,
        float deltaSeconds, float turnSpeed, float tolerance, float maxDelay, out bool attackNow)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        attackNow = false;
        if (attackRequested && !_attackPending)
        {
            _attackPending = true;
            _pendingSeconds = 0f;
            _pendingStanceSeconds = stanceSeconds;
        }

        if (sprintHeld && !_attackPending)
            StanceSeconds = 0f;
        else
            StanceSeconds = MathF.Max(0f, StanceSeconds - deltaSeconds);

        FacesAim = aimHeld || _attackPending || StanceSeconds > 0f;
        if (!FacesAim)
            return heading;

        heading = AngleMath.TurnToward(heading, aimYaw, turnSpeed * deltaSeconds);
        if (_attackPending)
        {
            _pendingSeconds += deltaSeconds;
            var aligned = MathF.Abs(AngleMath.WrapAngle(aimYaw - heading)) <= tolerance;
            if (aligned || _pendingSeconds >= maxDelay)
            {
                attackNow = true;
                _attackPending = false;
                StanceSeconds = MathF.Max(StanceSeconds, _pendingStanceSeconds);
            }
        }

        return heading;
    }
}
