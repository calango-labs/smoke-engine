using Smoke.Extensions;

namespace Smoke.Core;

/// <summary>Frame timing slice distinguishing always-running render delta from pausable simulation delta.</summary>
public readonly struct SimulationFrameStep
{
    public SimulationFrameStep(
        double renderDeltaSeconds,
        double simulationDeltaSeconds,
        int fixedStepCount,
        double fixedStepSeconds,
        double interpolationAlpha,
        ulong simulationTick,
        bool isSimulationPaused)
    {
        RenderDeltaSeconds = renderDeltaSeconds;
        SimulationDeltaSeconds = simulationDeltaSeconds;
        FixedStepCount = fixedStepCount;
        FixedStepSeconds = fixedStepSeconds;
        InterpolationAlpha = interpolationAlpha;
        SimulationTick = simulationTick;
        IsSimulationPaused = isSimulationPaused;
    }

    public double RenderDeltaSeconds { get; }
    public double SimulationDeltaSeconds { get; }
    public int FixedStepCount { get; }
    public double FixedStepSeconds { get; }
    public double InterpolationAlpha { get; }
    public ulong SimulationTick { get; }
    public bool IsSimulationPaused { get; }
}

/// <summary>
/// Keeps frame timing active while fixed-step simulation is paused.
/// </summary>
public sealed class SimulationClock
{
    private readonly FixedStepClock _fixedClock;
    private readonly double _maxFrameDeltaSeconds;

    public SimulationClock(
        double fixedStepSeconds = 1.0 / 60.0,
        int maxCatchUpSteps = 5,
        double maxFrameDeltaSeconds = 0.25)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxFrameDeltaSeconds);

        _fixedClock = new FixedStepClock(fixedStepSeconds, maxCatchUpSteps);
        _maxFrameDeltaSeconds = maxFrameDeltaSeconds;
    }

    public double FixedStepSeconds => _fixedClock.StepSeconds;
    public int MaxCatchUpSteps => _fixedClock.MaxCatchUpSteps;
    public double MaxFrameDeltaSeconds => _maxFrameDeltaSeconds;
    public double AccumulatedSeconds => _fixedClock.AccumulatedSeconds;
    public double TotalRenderTimeSeconds { get; private set; }
    public double TotalSimulationTimeSeconds { get; private set; }
    public ulong SimulationTick { get; private set; }
    public bool IsPaused { get; private set; }

    public void Reset()
    {
        _fixedClock.Reset();
        TotalRenderTimeSeconds = 0;
        TotalSimulationTimeSeconds = 0;
        SimulationTick = 0;
        IsPaused = false;
    }

    public void RestoreTiming(ulong simulationTick, double totalSimulationTimeSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(totalSimulationTimeSeconds);

        _fixedClock.Reset();
        SimulationTick = simulationTick;
        TotalSimulationTimeSeconds = totalSimulationTimeSeconds;
    }

    public SimulationFrameStep Advance(double rawDeltaSeconds, bool pauseSimulation)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rawDeltaSeconds);

        var renderDt = Math.Min(rawDeltaSeconds, _maxFrameDeltaSeconds);
        TotalRenderTimeSeconds += renderDt;

        if (pauseSimulation)
        {
            if (!IsPaused)
                _fixedClock.Reset();
            IsPaused = true;
            return new SimulationFrameStep(
                renderDeltaSeconds: renderDt,
                simulationDeltaSeconds: 0.0,
                fixedStepCount: 0,
                fixedStepSeconds: _fixedClock.StepSeconds,
                interpolationAlpha: 0.0,
                simulationTick: SimulationTick,
                isSimulationPaused: true);
        }

        IsPaused = false;
        var steps = _fixedClock.TakeSteps(renderDt);
        if (steps > 0)
        {
            SimulationTick += (ulong)steps;
            TotalSimulationTimeSeconds += steps * _fixedClock.StepSeconds;
        }

        return new SimulationFrameStep(
            renderDeltaSeconds: renderDt,
            simulationDeltaSeconds: renderDt,
            fixedStepCount: steps,
            fixedStepSeconds: _fixedClock.StepSeconds,
            interpolationAlpha: _fixedClock.Alpha,
            simulationTick: SimulationTick,
            isSimulationPaused: false);
    }
}
