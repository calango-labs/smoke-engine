using Smoke.Extensions;
using System.Diagnostics;

namespace Smoke.Core;

/// <summary>Fixed-timestep accumulator clock with catch-up clamping and render interpolation alpha.</summary>
public sealed class FixedStepClock
{
    private readonly double _stepSeconds;
    private readonly int _maxCatchUpSteps;
    private long? _previousTimestamp;
    private double _accumulatedSeconds;
    private readonly bool _primeFirstStep;
    private bool _primed;

    /// <summary>Creates a clock that emits steps of <paramref name="stepSeconds"/> and never more than <paramref name="maxCatchUpSteps"/> per call.</summary>
    /// <param name="stepSeconds">The finite, positive duration of one step.</param>
    /// <param name="maxCatchUpSteps">The most steps one call returns; time beyond it is dropped, so a hitch or a debugger pause cannot make the caller spiral through catch-up.</param>
    /// <param name="primeFirstStep">
    /// When true, the first call after construction or <see cref="Reset"/> returns exactly one step whatever the elapsed time,
    /// so a scene is posed before time starts accumulating.
    /// </param>
    public FixedStepClock(double stepSeconds, int maxCatchUpSteps = 5, bool primeFirstStep = false)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(stepSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCatchUpSteps);
        _stepSeconds = stepSeconds;
        _maxCatchUpSteps = maxCatchUpSteps;
        _primeFirstStep = primeFirstStep;
    }

    public double StepSeconds => _stepSeconds;
    public int MaxCatchUpSteps => _maxCatchUpSteps;
    public double AccumulatedSeconds => _accumulatedSeconds;

    /// <summary>Fractional remainder in [0, 1) between the last completed fixed step and the next.</summary>
    public double Alpha => _accumulatedSeconds / _stepSeconds;

    /// <summary>Clears accumulated time and timestamp history (e.g., after pause or window minimize).</summary>
    public void Reset()
    {
        _previousTimestamp = null;
        _accumulatedSeconds = 0;
        _primed = false;
    }

    /// <summary>Samples wall-clock elapsed time since the previous call and returns how many fixed steps are due.</summary>
    public int TakeSteps(bool active)
    {
        if (!active)
        {
            Reset();
            return 0;
        }

        var timestamp = Stopwatch.GetTimestamp();
        var previousTimestamp = _previousTimestamp;
        _previousTimestamp = timestamp;
        if (previousTimestamp is not { } previous)
            return _primeFirstStep ? TakeSteps(0d) : 0;

        var elapsed = Stopwatch.GetElapsedTime(previous, timestamp).TotalSeconds;
        return TakeSteps(elapsed);
    }

    /// <summary>
    /// Advances the accumulator by an explicit elapsed duration and returns how many fixed steps are due. With
    /// <c>primeFirstStep</c>, the first call after construction or <see cref="Reset"/> returns one step and ignores the duration.
    /// </summary>
    public int TakeSteps(double elapsedSeconds)
    {
        if (_primeFirstStep && !_primed)
        {
            _primed = true;
            return 1;
        }

        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(elapsedSeconds);

        _accumulatedSeconds = Math.Min(_accumulatedSeconds + elapsedSeconds, _maxCatchUpSteps * _stepSeconds);
        var steps = (int)(_accumulatedSeconds / _stepSeconds);
        _accumulatedSeconds -= steps * _stepSeconds;
        return steps;
    }
}
