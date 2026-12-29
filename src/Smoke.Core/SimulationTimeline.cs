using Smoke.Extensions;

namespace Smoke.Core;

/// <summary>Serializable point-in-time state of a <see cref="SimulationTimeline"/>.</summary>
public readonly record struct SimulationTimelineSnapshot(
    SimulationTime CurrentTime, bool IsPaused, double FractionalMicroseconds = 0d);

/// <summary>
/// Monotonic simulation timeline with explicit microsecond units, pause control, drift-free fractional
/// second advancement, and direct fast-forward jumps decoupled from fixed-step physics loops.
/// </summary>
public sealed class SimulationTimeline
{
    private double _fractionalMicroseconds;

    public SimulationTimeline(SimulationTime initialTime = default, bool isPaused = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialTime.Microseconds, nameof(initialTime));
        CurrentTime = initialTime;
        IsPaused = isPaused;
    }

    public SimulationTime CurrentTime { get; private set; }
    public bool IsPaused { get; private set; }

    public void Pause() => IsPaused = true;

    public void Resume() => IsPaused = false;

    public void SetPaused(bool paused) => IsPaused = paused;

    /// <summary>
    /// Advances the timeline by <paramref name="delta"/> when not paused.
    /// Returns the applied delta (zero when paused).
    /// </summary>
    public SimulationTime Advance(SimulationTime delta)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta.Microseconds, nameof(delta));
        if (IsPaused || delta.Microseconds == 0)
            return SimulationTime.Zero;

        CurrentTime += delta;
        return delta;
    }

    /// <summary>
    /// Advances the timeline by a non-negative floating-point duration in seconds when not paused,
    /// retaining sub-microsecond remainders so repeated fixed steps do not drift.
    /// </summary>
    public SimulationTime AdvanceSeconds(double deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (IsPaused || deltaSeconds == 0d)
            return SimulationTime.Zero;

        var totalMicroseconds = deltaSeconds * SimulationTime.MicrosecondsPerSecond + _fractionalMicroseconds;
        var whole = Math.Floor(totalMicroseconds);
        if (whole >= 9223372036854775808.0)
            throw new OverflowException("Simulation timeline advance exceeds Int64 microsecond range.");

        var wholeMicroseconds = (long)whole;
        var nextTime = new SimulationTime(checked(CurrentTime.Microseconds + wholeMicroseconds));
        _fractionalMicroseconds = totalMicroseconds - whole;
        CurrentTime = nextTime;
        return SimulationTime.FromMicroseconds(wholeMicroseconds);
    }

    /// <summary>
    /// Advances the timeline by the fixed simulation steps completed in <paramref name="frameStep"/>,
    /// honoring both the frame step pause state and this timeline's pause state.
    /// </summary>
    public SimulationTime AdvanceFrom(in SimulationFrameStep frameStep)
    {
        if (IsPaused || frameStep.IsSimulationPaused || frameStep.FixedStepCount <= 0)
            return SimulationTime.Zero;

        return AdvanceSeconds(frameStep.FixedStepCount * frameStep.FixedStepSeconds);
    }

    /// <summary>
    /// Jumps the timeline forward by <paramref name="delta"/> without stepping a fixed-step physics loop.
    /// By default respects <see cref="IsPaused"/>; pass <paramref name="allowWhilePaused"/> to skip time while paused.
    /// </summary>
    public SimulationTime FastForward(SimulationTime delta, bool allowWhilePaused = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta.Microseconds, nameof(delta));
        if ((IsPaused && !allowWhilePaused) || delta.Microseconds == 0)
            return SimulationTime.Zero;

        CurrentTime += delta;
        return delta;
    }

    public SimulationTimelineSnapshot CaptureSnapshot() => new(CurrentTime, IsPaused, _fractionalMicroseconds);

    public void Restore(in SimulationTimelineSnapshot snapshot)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(snapshot.FractionalMicroseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(snapshot.FractionalMicroseconds, 1d);
        Restore(snapshot.CurrentTime, snapshot.IsPaused);
        _fractionalMicroseconds = snapshot.FractionalMicroseconds;
    }

    public void Restore(SimulationTime currentTime, bool isPaused = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentTime.Microseconds, nameof(currentTime));
        CurrentTime = currentTime;
        IsPaused = isPaused;
        _fractionalMicroseconds = 0d;
    }

    public void Reset() => Restore(SimulationTime.Zero, isPaused: false);
}
