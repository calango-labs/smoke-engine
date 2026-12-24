using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>A timed transition from one pose or blend target to another.</summary>
/// <remarks>
/// <see cref="Weight"/> is the target's blend weight: 0 when the crossfade starts, 1 once <see cref="Duration"/> has
/// elapsed, and non-decreasing in between. It follows smoothstep, <c>3p² - 2p³</c> of the progress <c>p</c>, so the
/// transition starts and ends without a velocity jump. A zero duration completes at once. Use the weight with
/// <see cref="PoseBlend.Lerp(ReadOnlySpan{JointTransform}, ReadOnlySpan{JointTransform}, float, Span{JointTransform})"/>
/// to fade between poses, or to fade a blend parameter between two values.
/// </remarks>
/// <param name="Duration">The transition length in seconds.</param>
/// <param name="Elapsed">The seconds elapsed since the transition started.</param>
public record struct Crossfade(float Duration, float Elapsed)
{
    /// <summary>Starts a crossfade of <paramref name="duration"/> seconds.</summary>
    public static Crossfade Start(float duration)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(duration);
        return new Crossfade(duration, 0f);
    }

    /// <summary>The fraction of the duration elapsed, in [0, 1].</summary>
    public readonly float Progress => Duration > 0f ? Math.Clamp(Elapsed / Duration, 0f, 1f) : 1f;

    /// <summary>The target's weight in [0, 1]; the source's weight is <c>1 - Weight</c>.</summary>
    public readonly float Weight
    {
        get
        {
            var progress = Progress;
            return progress * progress * (3f - 2f * progress);
        }
    }

    public readonly bool IsComplete => Elapsed >= Duration;

    /// <summary>Advances the crossfade by <paramref name="seconds"/>. Elapsed time stops at the duration.</summary>
    public void Advance(float seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(seconds);
        Elapsed = MathF.Min(Elapsed + seconds, Duration);
    }
}
