using System.Numerics;

namespace Smoke.Animation;

/// <summary>Describes how a looping locomotion clip covers ground and where it can rest.</summary>
/// <remarks>
/// All rates are per caller-defined step, such as one fixed update or one present, so the result depends only on the
/// sequence of displacements. Lengths use the caller's ground units, scaled with the character.
/// </remarks>
/// <param name="ClipDuration">The loop length in clip seconds.</param>
/// <param name="StrideLength">The ground distance covered by one loop of the clip.</param>
/// <param name="NeutralTime">A clip time with a neutral pose, such as the feet passing, in [0, duration).</param>
/// <param name="NeutralInterval">The clip time between neutral poses. It divides the duration (half of it for two per loop).</param>
/// <param name="SpeedSmoothing">The fraction, in (0, 1], by which the smoothed speed approaches each step's distance.</param>
/// <param name="StopSpeed">The smoothed distance per step at or below which the clip settles instead of walking.</param>
/// <param name="SettleStep">The most clip time a settling character advances per step toward the next neutral pose.</param>
/// <param name="MaxTurn">The most radians a character turns per step toward its direction of motion.</param>
public readonly record struct LocomotionSettings(float ClipDuration, float StrideLength, float NeutralTime, float NeutralInterval,
    float SpeedSmoothing, float StopSpeed, float SettleStep, float MaxTurn)
{
    /// <summary>Throws when a setting is outside its documented range.</summary>
    public void Validate()
    {
        if (!(float.IsFinite(ClipDuration) && ClipDuration > 0f))
            throw new ArgumentOutOfRangeException(nameof(ClipDuration), "The clip duration must be positive and finite.");
        if (!(float.IsFinite(StrideLength) && StrideLength > 0f))
            throw new ArgumentOutOfRangeException(nameof(StrideLength), "The stride length must be positive and finite.");
        if (!(NeutralTime >= 0f && NeutralTime < ClipDuration))
            throw new ArgumentOutOfRangeException(nameof(NeutralTime), "The neutral time must lie in [0, duration).");
        var loops = ClipDuration / NeutralInterval;
        if (!(NeutralInterval > 0f && loops >= 1f - 1e-4f && MathF.Abs(loops - MathF.Round(loops)) < 1e-4f))
            throw new ArgumentOutOfRangeException(nameof(NeutralInterval), "The neutral interval must divide the duration.");
        if (!(SpeedSmoothing > 0f && SpeedSmoothing <= 1f))
            throw new ArgumentOutOfRangeException(nameof(SpeedSmoothing), "The speed smoothing must lie in (0, 1].");
        if (!(float.IsFinite(StopSpeed) && StopSpeed >= 0f))
            throw new ArgumentOutOfRangeException(nameof(StopSpeed), "The stop speed must be non-negative and finite.");
        if (!(float.IsFinite(SettleStep) && SettleStep > 0f))
            throw new ArgumentOutOfRangeException(nameof(SettleStep), "The settle step must be positive and finite.");
        if (!(float.IsFinite(MaxTurn) && MaxTurn > 0f))
            throw new ArgumentOutOfRangeException(nameof(MaxTurn), "The maximum turn must be positive and finite.");
    }
}

/// <summary>The playback state of one character's locomotion clip.</summary>
/// <param name="Time">The clip time in [0, duration).</param>
/// <param name="Speed">The smoothed ground distance per step.</param>
/// <param name="Yaw">The facing in radians about +Y, in (-π, π]. Zero faces +Z, and π/2 faces +X.</param>
public record struct LocomotionState(float Time, float Speed, float Yaw)
{
    /// <summary>The facing as a rotation about +Y.</summary>
    public readonly Quaternion Orientation => Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw);
}

/// <summary>Stride-matched playback of a looping locomotion clip with turn-limited facing.</summary>
/// <remarks>
/// While moving, the clip advances by <c>speed / strideLength * duration</c> per step, so its playback rate is
/// proportional to the smoothed ground speed and the feet cover the distance the character moves. The facing turns
/// along the shorter arc toward the step's displacement by at most <see cref="LocomotionSettings.MaxTurn"/>. A step
/// without displacement keeps the facing. Once the smoothed speed falls to the stop speed, the clip settles forward
/// to the next neutral pose by at most <see cref="LocomotionSettings.SettleStep"/> per step and then holds it. The
/// evaluation is deterministic and allocates nothing.
/// </remarks>
public static class LocomotionPlayback
{
    /// <summary>Advances one step for a ground-plane displacement, X to the right and Y forward along +Z.</summary>
    /// <returns><see langword="true"/> while the clip walks; <see langword="false"/> while it settles or holds.</returns>
    public static bool Step(ref LocomotionState state, in LocomotionSettings settings, Vector2 displacement)
    {
        var distance = displacement.Length();
        if (!float.IsFinite(distance))
            throw new ArgumentOutOfRangeException(nameof(displacement), "The displacement must be finite.");
        state.Speed += (distance - state.Speed) * settings.SpeedSmoothing;
        if (distance > 0f)
            state.Yaw = TurnToward(state.Yaw, MathF.Atan2(displacement.X, displacement.Y), settings.MaxTurn);

        if (state.Speed > settings.StopSpeed)
        {
            state.Time = Wrap(state.Time + state.Speed / settings.StrideLength * settings.ClipDuration, settings.ClipDuration);
            return true;
        }

        var neutral = NextNeutralTime(state.Time, settings);
        state.Time = Wrap(Math.Min(state.Time + settings.SettleStep, neutral), settings.ClipDuration);
        return false;
    }

    /// <summary>The first neutral clip time at or after <paramref name="time"/>, unwrapped, so it may pass the duration.</summary>
    public static float NextNeutralTime(float time, in LocomotionSettings settings)
    {
        // The tolerance keeps a held pose stable when wrapping leaves it a rounding error past the neutral time.
        var intervals = MathF.Ceiling((time - settings.NeutralTime) / settings.NeutralInterval - 1e-4f);
        return settings.NeutralTime + intervals * settings.NeutralInterval;
    }

    /// <summary>Rotates <paramref name="yaw"/> toward <paramref name="target"/> along the shorter arc by at most <paramref name="maxTurn"/>.</summary>
    /// <returns>An angle in (-π, π].</returns>
    public static float TurnToward(float yaw, float target, float maxTurn)
    {
        var delta = WrapAngle(target - yaw);
        return WrapAngle(yaw + Math.Clamp(delta, -maxTurn, maxTurn));
    }

    /// <summary>Wraps an angle into (-π, π].</summary>
    public static float WrapAngle(float angle)
    {
        var wrapped = MathF.IEEERemainder(angle, MathF.Tau);
        return wrapped <= -MathF.PI ? wrapped + MathF.Tau : wrapped;
    }

    private static float Wrap(float time, float duration)
    {
        var wrapped = time % duration;
        return wrapped < 0f ? wrapped + duration : wrapped;
    }
}
